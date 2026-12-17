using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kyc.Tests.Integration;

/// <summary>
/// The whole path on a disposable database: a published requirements workflow with two documents, capture, assessments,
/// persistence, the reviewer's view, a decision by exception with a second person, and removal of the captured values.
/// </summary>
public sealed class AssessmentTests(ExceptionMechanicsFactory factory) : IClassFixture<ExceptionMechanicsFactory>
{
    private const string HolderName = "SAMPLE PERSON";
    private FakeProcessingClient Fake => factory.Processing;

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    private async Task<T> Db<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private Task<List<AssessmentRecord>> Records(Guid id) =>
        Db(db => db.AssessmentRecords.AsNoTracking().Where(r => r.KycSessionId == id).OrderBy(r => r.Id).ToListAsync());

    private static RequirementInput Requirement(string key, RequiredDocumentType type, int order, params string[] sides) =>
        new(key, key, type, true, order, null, null, null, null, true, 2, null, null, null,
            sides.Select((s, i) => new RequirementSideInput(s, s, null, i + 1, true)).ToList());

    private static async Task<HttpResponseMessage> Capture(HttpClient c, Guid id, string requirement, string side)
    {
        var form = new MultipartFormDataContent { { new StringContent("0"), "expectedAttempt" } };
        var file = new ByteArrayContent(ApiHelpers.Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        return await c.PostAsync($"/api/kyc/sessions/{id}/requirements/{requirement}/sides/{side}/capture", form);
    }

    /// <summary>Publishes a PAN + Aadhaar workflow, runs one applicant through it, and puts the seeded default back.</summary>
    private async Task<Guid> SubmittedAsync(Action? arrange = null)
    {
        Fake.ResetAnalyze();
        Fake.ResetCross();
        Fake.Outcome = "SUCCESS";
        Fake.AnalyzeFollowHint = true;
        arrange?.Invoke();

        var admin = await Admin();
        var code = "AS_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Assessments {code}", "test")))
            .ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest(
        [
            Requirement("PAN_ID", RequiredDocumentType.PAN, 1, "FRONT"),
            Requirement("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2, "FRONT", "BACK"),
        ]), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null)))
            .ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        try
        {
            var (state, client) = await factory.NewSessionAsync();
            (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
            foreach (var (requirement, side) in new[] { ("PAN_ID", "FRONT"), ("AADHAAR_ID", "FRONT"), ("AADHAAR_ID", "BACK") })
            {
                var captured = await Capture(client, state.Id, requirement, side);
                Assert.True(captured.IsSuccessStatusCode, await captured.Content.ReadAsStringAsync());
            }
            var done = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
            Assert.True(done.ManualReviewRequired);
            return state.Id;
        }
        finally
        {
            var all = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
            var seeded = all.Single(d => d.Code == ApiHelpers.SeededDefault);
            if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
            Fake.ResetCross();
        }
    }

    private static async Task<CaseAssessmentsDto> View(HttpClient staff, Guid id)
    {
        var response = await staff.GetAsync($"/api/reviews/{id}/assessments");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<CaseAssessmentsDto>();
    }

    private static Task<HttpResponseMessage> Refresh(HttpClient staff, Guid id) =>
        staff.PostAsync($"/api/reviews/{id}/assessments/refresh", null);

    private static AssessmentResult Overall(CaseAssessmentsDto view) => view.Items
        .Single(i => i.Assessment.AssessmentType == AssessmentType.CROSS_DOCUMENT && i.Assessment.FieldKey is null).Assessment;

    [Fact]
    public async Task Submission_records_every_assessment_per_document_and_page_and_none_passes_without_an_approved_method()
    {
        var id = await SubmittedAsync();
        var view = await View(await Admin(), id);
        var items = view.Items.Select(i => i.Assessment).ToList();

        Assert.False(view.AllMandatorySatisfied);
        Assert.Empty(view.Missing);
        Assert.DoesNotContain(items, a => a.Outcome == CheckOutcome.PASSED);
        foreach (var document in new[] { "PAN_ID", "AADHAAR_ID" })
        {
            Assert.Contains(items, a => a.RequirementKey == document && a.AssessmentType == AssessmentType.DOCUMENT_CLASSIFICATION
                && a.ReasonCode.EndsWith("_METHOD_NOT_APPROVED"));
            Assert.Contains(items, a => a.RequirementKey == document && a.AssessmentType == AssessmentType.FACE_MATCH
                && a.Outcome == CheckOutcome.UNAVAILABLE);
        }
        Assert.Contains(items, a => a.RequirementKey == "AADHAAR_ID" && a.PageKey == PageKey.BACK
            && a.AssessmentType == AssessmentType.OCR_EXTRACTION);
        Assert.Contains(items, a => a.AssessmentType == AssessmentType.PRESENTATION_ATTACK && a.Outcome == CheckOutcome.UNAVAILABLE);
        Assert.Contains(items, a => a.AssessmentType == AssessmentType.INJECTION_REPLAY && a.Outcome == CheckOutcome.UNAVAILABLE);
        Assert.All(items, a =>
        {
            Assert.Equal(id.ToString(), a.CaseId);
            Assert.False(string.IsNullOrEmpty(a.RuleVersion));
            Assert.False(string.IsNullOrEmpty(a.PolicyVersion));
            Assert.False(string.IsNullOrEmpty(a.IdempotencyKey));
            Assert.False(string.IsNullOrEmpty(a.CorrelationId));
        });
    }

    [Fact]
    public async Task Compared_values_stay_with_their_source_and_reach_neither_the_records_nor_the_audit()
    {
        var id = await SubmittedAsync(() => Fake.CrossOutcome = "FAILED");
        var view = await View(await Admin(), id);

        Assert.Equal(CheckOutcome.FAILED, Overall(view).Outcome);
        Assert.Equal(ReasonCategory.DATA_CONFLICT, Overall(view).ReasonCategory);
        Assert.Contains(view.Items, i => i.Assessment.FieldKey == "person.full_name" && i.Assessment.Outcome == CheckOutcome.FAILED);
        var names = view.SourceValues.Where(v => v.FieldKey == "person.full_name").ToList();
        Assert.Equal(["AADHAAR_ID", "PAN_ID"], names.Select(v => v.RequirementKey).Order().ToList());

        var records = await Records(id);
        var events = await Db(db => db.DecisionEvents.AsNoTracking().Where(e => e.KycSessionId == id).ToListAsync());
        var audit = await Db(db => db.AdminAuditLogs.AsNoTracking().Where(a => a.EntityId == id.ToString()).ToListAsync());
        var written = System.Text.Json.JsonSerializer.Serialize(new
        {
            records = records.Select(r => r.ToContract()), events = events.Select(e => new { e.Explanation, e.CheckType }), audit,
        });
        Assert.DoesNotContain(HolderName, written);
        Assert.DoesNotContain("ABCPD1234E", written);
        Assert.True(events.Count(e => e.EventType == EventType.CHECK_RECORDED) >= records.Count);
    }

    [Fact]
    public async Task A_comment_that_repeats_the_holders_name_is_not_stored()
    {
        var id = await SubmittedAsync();
        var admin = await Admin();

        var refused = await admin.ReviewAsync(id, ReviewAction.COMMENT, "Sample Person looks like the photograph.");

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.False(await Db(db => db.ReviewRecords.AnyAsync(r => r.KycSessionId == id)));
        Assert.True((await admin.ReviewAsync(id, ReviewAction.COMMENT, "The holder looks like the photograph.")).IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("UNAVAILABLE", CheckOutcome.UNAVAILABLE, "SERVICE_UNAVAILABLE")]
    [InlineData("INVALID", CheckOutcome.INCONCLUSIVE, "INVALID_RESPONSE")]
    public async Task A_comparison_that_cannot_be_used_is_recorded_as_such(string mode, CheckOutcome outcome, string code)
    {
        var id = await SubmittedAsync(() => Fake.CrossMode = mode);
        var found = Overall(await View(await Admin(), id));

        Assert.Equal((outcome, code), (found.Outcome, found.ReasonCode));
    }

    [Fact]
    public async Task Running_again_adds_only_what_changed_and_keeps_the_earlier_revision()
    {
        var id = await SubmittedAsync(() => Fake.CrossMode = "UNAVAILABLE");
        var admin = await Admin();
        var before = await Records(id);

        Fake.CrossMode = "UNAVAILABLE";
        (await Refresh(admin, id)).EnsureSuccessStatusCode();
        Assert.Equal(before.Count, (await Records(id)).Count);

        Fake.ResetCross();
        var refreshed = await (await Refresh(admin, id)).ReadAsync<CaseAssessmentsDto>();
        var after = await Records(id);
        var overall = AssessmentType.CROSS_DOCUMENT + "///";

        Assert.Equal([1, 2], after.Where(r => r.SubjectKey == overall).Select(r => r.Revision).ToList());
        Assert.Equal(CheckOutcome.UNAVAILABLE, after.First(r => r.SubjectKey == overall).Outcome);
        Assert.Equal(2, Overall(refreshed).Revision);
        Assert.Equal(before.Select(r => r.AssessmentId), after.Take(before.Count).Select(r => r.AssessmentId));
    }

    [Fact]
    public async Task A_recorded_assessment_cannot_be_changed_or_removed()
    {
        var id = await SubmittedAsync();

        await Assert.ThrowsAsync<SqlException>(() => Db(db =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE AssessmentRecords SET Outcome = 'PASSED' WHERE KycSessionId = {id}")));
        await Assert.ThrowsAsync<SqlException>(() => Db(db =>
            db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM AssessmentRecords WHERE KycSessionId = {id}")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Db(async db =>
        {
            var record = await db.AssessmentRecords.FirstAsync(r => r.KycSessionId == id);
            record.Explanation = "rewritten";
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Only_an_administrator_runs_assessments_again_and_an_anonymous_caller_sees_none()
    {
        var id = await SubmittedAsync();
        var operatorClient = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        var approver = await factory.ApproverAsync();

        await View(operatorClient, id);
        // A person who only gives second approvals sees a case only once it is waiting for them.
        Assert.Equal(HttpStatusCode.Forbidden, (await approver.GetAsync($"/api/reviews/{id}/assessments")).StatusCode);
        (await factory.RequestExceptionAsync(await Admin(), id)).EnsureSuccessStatusCode();
        await View(approver, id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Refresh(operatorClient, id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Refresh(approver, id)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync($"/api/reviews/{id}/assessments")).StatusCode);
    }

    [Fact]
    public async Task An_ordinary_approval_is_refused_and_an_exception_needs_a_second_person_without_rewriting_the_assessments()
    {
        var id = await SubmittedAsync(() => Fake.CrossOutcome = "FAILED");
        var admin = await Admin();
        await factory.ApproverAsync(); // records staff references, so that independence can be shown
        var evidence = await factory.CurrentEvidenceAsync(id);

        var approve = await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: evidence);
        Assert.False(approve.IsSuccessStatusCode);
        var before = await Records(id);

        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        var self = await admin.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: evidence);
        Assert.False(self.IsSuccessStatusCode);
        Assert.Equal(ReviewStatus.PENDING, await Db(db => db.KycSessions.Where(s => s.Id == id).Select(s => s.ReviewStatus).SingleAsync()));

        var second = await (await factory.ApproverAsync()).ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: evidence);
        Assert.True(second.IsSuccessStatusCode, await second.Content.ReadAsStringAsync());
        Assert.Contains("does not turn a check into a pass", await Db(db => db.DecisionEvents
            .Where(e => e.KycSessionId == id && e.EventType == EventType.EXCEPTION_APPROVED).Select(e => e.Explanation).SingleAsync()));

        Assert.Equal(before.Select(r => (r.AssessmentId, r.Outcome)), (await Records(id)).Select(r => (r.AssessmentId, r.Outcome)));
        Assert.Equal(CheckOutcome.FAILED, Overall(await View(admin, id)).Outcome);
        Assert.Equal(HttpStatusCode.Conflict, (await Refresh(admin, id)).StatusCode);

        // Removing the images and values leaves the record of what was assessed.
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Kyc.API.Services.CasePurgeService>().RunDueAsync(default);
        var purged = await View(admin, id);
        Assert.Equal(before.Count, (await Records(id)).Count);
        Assert.False(purged.AllMandatorySatisfied);
        Assert.DoesNotContain(purged.SourceValues, v => v.Value == HolderName);
    }

    [Fact]
    public async Task A_session_of_the_seeded_workflow_is_assessed_and_read_through_the_same_path()
    {
        Fake.ResetCross();
        var (state, _) = await factory.ManualReviewSessionAsync();
        var view = await View(await Admin(), state.Id);

        Assert.False(view.AllMandatorySatisfied);
        Assert.NotEmpty(view.Items);
        Assert.DoesNotContain(view.Items, i => i.Assessment.AssessmentType == AssessmentType.CROSS_DOCUMENT
            && i.Assessment.Outcome == CheckOutcome.PASSED);
    }
}

/// <summary>TEST ONLY: a matrix in which one control is designated non-waivable, to show that the API enforces the column.</summary>
public sealed class NonWaivableFactory : KycApiFactory
{
    protected override bool ExceptionsUnrestricted => true;

    public const string Code = "ASSESSMENT_PRESENTATION_ATTACK_UNAVAILABLE";

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<Kyc.API.Services.Assurance.AssuranceMatrix>();
            services.AddSingleton(new Kyc.API.Services.Assurance.AssuranceMatrix(new HashSet<string> { Code }));
        });
    }
}

public sealed class NonWaivableControlTests(NonWaivableFactory factory) : IClassFixture<NonWaivableFactory>
{
    [Fact]
    public async Task A_control_designated_non_waivable_takes_no_exception()
    {
        var (state, _) = await factory.ManualReviewSessionAsync();
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

        var refused = await factory.RequestExceptionAsync(admin, state.Id);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("NON_WAIVABLE_CONTROL", await refused.Content.ReadAsStringAsync());
        var context = await (await admin.GetAsync($"/api/reviews/{state.Id}/decision")).ReadAsync<ReviewContextDto>();
        Assert.Equal([NonWaivableFactory.Code], context.NoException);
        // Rejecting it stays possible: the control restrains approval, not a decision.
        (await admin.RejectAsync(state.Id)).EnsureSuccessStatusCode();
    }
}
