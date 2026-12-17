using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kyc.Tests.Integration;

/// <summary>The comparison method approved inside this host only, so that a comparison can pass and then be taken away.</summary>
public sealed class ApprovedComparisonFactory : KycApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.Replace(ServiceDescriptor.Singleton(
            new ApprovedDocumentRoutes(new HashSet<string> { CrossDocumentAssessmentProducer.MethodId }))));
    }
}

/// <summary>
/// A comparison between documents satisfies its requirement only against the pages and the readings it was made from, while
/// those are still the ones the case holds. PAN and Aadhaar are captured through the applicant endpoints.
/// </summary>
public sealed class CrossDocumentBindingTests(ApprovedComparisonFactory factory) : IClassFixture<ApprovedComparisonFactory>
{
    private const string Cross = "ASSESSMENT_CROSS_DOCUMENT_";
    private static readonly (string Requirement, string Side)[] Pages = [("PAN_ID", "FRONT"), ("AADHAAR_ID", "FRONT"), ("AADHAAR_ID", "BACK")];

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    private async Task<T> WithScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    private async Task Change(Func<KycDbContext, Task> f) => await WithScope(async s =>
    {
        var db = s.GetRequiredService<KycDbContext>();
        await f(db);
        return await db.SaveChangesAsync();
    });

    /// <summary>What the product's gate says about the comparison.</summary>
    private Task<List<string>> CrossBlockersAsync(Guid id) => WithScope(async s =>
        (await s.GetRequiredService<AutomatedApprovalGate>().BlockersAsync(id, default)).Where(b => b.StartsWith(Cross)).ToList());

    private Task<List<AssessmentRecord>> OverallAsync(Guid id) => WithScope(s => s.GetRequiredService<KycDbContext>().AssessmentRecords
        .AsNoTracking().Where(r => r.KycSessionId == id && r.SubjectKey == AssessmentSubjects.Key(AssessmentType.CROSS_DOCUMENT))
        .OrderBy(r => r.Revision).ToListAsync());

    private static RequirementInput Requirement(string key, RequiredDocumentType type, int order, params string[] sides) =>
        new(key, key, type, true, order, null, null, null, null, true, 2, null, null, null,
            sides.Select((s, i) => new RequirementSideInput(s, s, null, i + 1, true)).ToList());

    private static async Task CaptureAllAsync(HttpClient client, Guid id)
    {
        foreach (var (requirement, side) in Pages)
        {
            var overview = await (await client.GetAsync($"/api/kyc/sessions/{id}/requirements")).ReadAsync<RequirementsOverviewDto>();
            var attempt = overview.Requirements.Single(r => r.Key == requirement).Sides.Single(s => s.SideKey == side).AttemptsUsed;
            var file = new ByteArrayContent(ApiHelpers.Jpeg(6000 + attempt + side.Length + requirement.Length));
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            var form = new MultipartFormDataContent { { new StringContent(attempt.ToString()), "expectedAttempt" }, { file, "file", "c.jpg" } };
            var captured = await client.PostAsync($"/api/kyc/sessions/{id}/requirements/{requirement}/sides/{side}/capture", form);
            Assert.True(captured.IsSuccessStatusCode, await captured.Content.ReadAsStringAsync());
        }
    }

    private async Task<(Guid Id, HttpClient Client)> SubmittedAsync()
    {
        factory.Processing.ResetAnalyze();
        factory.Processing.ResetCross();
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.AnalyzeFollowHint = true;
        var admin = await Admin();
        var code = "XB_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Binding {code}", "test")))
            .ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest(
        [
            Requirement("PAN_ID", RequiredDocumentType.PAN, 1, "FRONT"),
            Requirement("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2, "FRONT", "BACK"),
        ]), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null)))
            .ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();

        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        await CaptureAllAsync(client, state.Id);
        var done = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        Assert.True(done.ManualReviewRequired);
        Assert.Equal(CheckOutcome.PASSED, Assert.Single(await OverallAsync(state.Id)).Outcome);
        return (state.Id, client);
    }

    /// <summary>A copy of a recorded comparison appended afterwards, as an answer that arrived late would be.</summary>
    private Task AppendAsync(Guid id, AssessmentRecord earlier, Action<AssessmentRecord>? change = null) => Change(async db =>
    {
        var source = await db.AssessmentRecords.SingleAsync(r => r.Id == earlier.Id);
        var late = (AssessmentRecord)db.Entry(source).CurrentValues.ToObject();
        var highest = await db.AssessmentRecords.Where(r => r.KycSessionId == id && r.SubjectKey == earlier.SubjectKey).MaxAsync(r => r.Revision);
        (late.Id, late.AssessmentId, late.Revision, late.IdempotencyKey, late.AssessedAt) =
            (0, Guid.NewGuid(), highest + 1, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        change?.Invoke(late);
        db.Add(late);
    });

    /// <summary>The same images read again: a new reading takes the place of the old one.</summary>
    private Task ReadAgainAsync(Guid id, string requirement) => Change(async db =>
    {
        var old = await db.DocumentOcrResults.SingleAsync(r => r.KycSessionId == id && r.RequirementKey == requirement && r.IsCurrent);
        var copy = (DocumentOcrResult)db.Entry(old).CurrentValues.ToObject();
        (copy.Id, copy.Attempt, copy.CreatedAt) = (Guid.NewGuid(), old.Attempt + 1, DateTimeOffset.UtcNow);
        old.IsCurrent = false;
        db.Add(copy);
    });

    [Fact]
    public async Task A_comparison_of_the_current_pages_and_readings_satisfies_its_requirement()
    {
        var (id, _) = await SubmittedAsync();
        Assert.Empty(await CrossBlockersAsync(id));
    }

    [Fact]
    public async Task Reading_a_document_again_ends_the_comparison_until_it_is_made_again()
    {
        var (id, _) = await SubmittedAsync();
        var first = Assert.Single(await OverallAsync(id));

        await ReadAgainAsync(id, "PAN_ID");
        Assert.Equal([Cross + "MISMATCHED"], await CrossBlockersAsync(id));

        (await (await Admin()).PostAsync($"/api/reviews/{id}/assessments/refresh", null)).EnsureSuccessStatusCode();
        Assert.Empty(await CrossBlockersAsync(id));
        Assert.Equal(2, (await OverallAsync(id)).Count);

        // The first answer arriving again does not count: it was made from a reading the case no longer uses.
        await AppendAsync(id, first);
        Assert.Equal([Cross + "MISMATCHED"], await CrossBlockersAsync(id));
    }

    [Fact]
    public async Task Replaced_documents_end_the_comparison_and_a_late_answer_about_them_stays_ineligible()
    {
        var (id, client) = await SubmittedAsync();
        var first = Assert.Single(await OverallAsync(id));
        var admin = await Admin();

        (await admin.PostAsJsonAsync($"/api/reviews/{id}/actions", new ReviewActionRequest(ReviewAction.REQUEST_INFO,
            "The documents cannot be read well enough", RecaptureTarget.DOCUMENT, "Please capture them again"), ApiHelpers.Json))
            .EnsureSuccessStatusCode();
        Assert.Equal([Cross + "MISMATCHED"], await CrossBlockersAsync(id));

        await CaptureAllAsync(client, id);
        (await client.CaptureAsync(id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
        Assert.Empty(await CrossBlockersAsync(id));

        await AppendAsync(id, first);
        Assert.Equal([Cross + "STALE"], await CrossBlockersAsync(id));
        Assert.Equal(first.EvidenceRefsJson, (await OverallAsync(id))[0].EvidenceRefsJson);
    }

    [Fact]
    public async Task A_page_added_after_the_comparison_ends_it()
    {
        var (id, _) = await SubmittedAsync();

        await Change(async db =>
        {
            var row = await db.SessionRequirementProgress.AsNoTracking().SingleAsync(p => p.KycSessionId == id && p.RequirementKey == "PAN_ID");
            var page = new CapturedEvidence
            {
                Id = Guid.NewGuid(), KycSessionId = id, EvidenceType = EvidenceType.DOCUMENT_BACK, RequirementKey = "PAN_ID", SideKey = "BACK",
                StorageKey = $"documents/{id:N}/extra.enc", ContentType = "image/jpeg", SizeBytes = 1, Sha256 = new string('D', 64),
                IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
            };
            db.Add(page);
            db.Add(new SessionRequirementProgress
            {
                Id = Guid.NewGuid(), KycSessionId = id, RequirementKey = "PAN_ID", SideKey = "BACK", ExpectedDocumentType = row.ExpectedDocumentType,
                CurrentEvidenceId = page.Id, Status = RequirementSideStatus.CAPTURED,
            });
        });

        // The reading no longer covers the pages the document holds, and the comparison did not look at the new one.
        Assert.Equal([Cross + "MISMATCHED"], await CrossBlockersAsync(id));
    }

    [Theory]
    [InlineData("nothing to compare")]
    [InlineData("readings not named")]
    [InlineData("one document only")]
    public async Task A_comparison_that_covers_less_than_the_case_holds_counts_for_nothing(string what)
    {
        var (id, _) = await SubmittedAsync();
        var first = Assert.Single(await OverallAsync(id));

        await AppendAsync(id, first, r =>
        {
            switch (what)
            {
                case "nothing to compare": (r.Outcome, r.EvidenceRefsJson, r.InputsJson) = (CheckOutcome.NOT_APPLICABLE, "[]", null); break;
                case "readings not named": r.InputsJson = null; break;
                default: r.EvidenceRefsJson = $"[\"{r.EvidenceRefs()[0]}\"]"; break;
            }
        });

        Assert.Equal([Cross + "MISMATCHED"], await CrossBlockersAsync(id));
    }
}
