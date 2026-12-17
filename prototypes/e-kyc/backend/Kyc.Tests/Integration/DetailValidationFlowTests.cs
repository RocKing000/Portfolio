using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Assurance;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Kyc.API.Services.Validation;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>
/// Detail validation through the real endpoints and the real gate. Identification is scripted, the reading comes from the
/// processing test double and the images are synthetic bytes: nothing here reads or verifies a document.
/// </summary>
[Collection("RoutedWorkflow")]
public sealed class DetailValidationFlowTests(AssuranceDoubleFactory factory) : IClassFixture<AssuranceDoubleFactory>
{
    private void Doubles(bool assuranceSatisfied = false, bool permitEverything = false)
    {
        factory.Toggles.AssuranceSatisfied = assuranceSatisfied;
        factory.Toggles.PermitEverything = permitEverything;
    }

    private async Task<HttpClient> AdminAsync() => await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    private void ResetFake()
    {
        Doubles();
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.ResetAnalyze();
        factory.Processing.AnalyzeAction = "PROCEED"; // not restored by ResetAnalyze
    }

    private async Task<HttpClient> RoutedDefaultAsync()
    {
        ResetFake();
        var admin = await AdminAsync();
        var code = "R7_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await SucceededAsync(admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Routed {code}", "t")))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await SucceededAsync(admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null)))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    /// <summary>A failed setup call is reported where it failed, with what the host logged, not at the call that follows it.</summary>
    private async Task<HttpResponseMessage> SucceededAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        if (!response.IsSuccessStatusCode)
            Assert.Fail($"{(int)response.StatusCode} {response.RequestMessage?.RequestUri?.AbsolutePath}: {await response.Content.ReadAsStringAsync()}\n"
                + string.Join("\n", factory.Logs.Lines.Where(l => l.StartsWith("Error ")).TakeLast(3)));
        return response;
    }

    private static async Task ResetDefaultAsync(HttpClient admin)
    {
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    private async Task<(Guid Id, HttpClient Client)> StartAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private static async Task PageAsync(HttpClient c, Guid id, byte kind, string which = "primary")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Image(kind)); file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "p.jpg");
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{id}/identity-document/{which}") { Content = form };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var r = await c.SendAsync(req);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    }

    private async Task<T> Scoped<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var s = factory.Services.CreateScope();
        return await f(s.ServiceProvider);
    }

    private Task<IReadOnlyList<string>> BlockersAsync(Guid id) => Scoped(s => s.GetRequiredService<AutomatedApprovalGate>().BlockersAsync(id, default));

    private async Task<List<string>> DetailBlockersAsync(Guid id) =>
        (await BlockersAsync(id)).Where(b => b.StartsWith("DETAILS_")).Order().ToList();

    private static async Task<List<OcrResultDto>> ReadingsAsync(HttpClient admin, Guid id) =>
        await (await admin.GetAsync($"/api/admin/sessions/{id}/ocr")).ReadAsync<List<OcrResultDto>>();

    [Fact]
    public async Task Valid_pan_details_raise_no_detail_blocker_and_approval_stays_closed()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            factory.Processing.AnalyzeDocumentType = "PAN";
            var (id, c) = await StartAsync();
            await PageAsync(c, id, PanFront);
            Assert.Empty(await DetailBlockersAsync(id));
            var all = await BlockersAsync(id);
            Assert.Contains("NO_APPROVED_DOCUMENT_ROUTE", all); // valid details are not authenticity

            var reading = Assert.Single(await ReadingsAsync(admin, id), r => r.IsCurrent);
            Assert.StartsWith("detail-rules/2+", reading.DetailRuleset);
            var pan = reading.Fields.Single(f => f.Name == "panNumber");
            Assert.Equal((true, "VALID"), (pan.Mandatory, pan.DetailOutcome));
            Assert.Null(pan.Value); // the identifier stays masked
        }
        finally { await ResetDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_doubtful_mandatory_detail_blocks_and_is_shown_as_such()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            factory.Processing.AnalyzeDocumentType = "PAN";
            factory.Processing.AnalyzeAction = "MANUAL_REVIEW"; // name read with medium confidence
            var (id, c) = await StartAsync();
            await PageAsync(c, id, PanFront);
            Assert.Contains("DETAILS_FIELD_UNCERTAIN", await DetailBlockersAsync(id));
            var name = (await ReadingsAsync(admin, id)).Single(r => r.IsCurrent).Fields.Single(f => f.Name == "name");
            Assert.Equal(("UNCERTAIN", "LOW_CONFIDENCE"), (name.DetailOutcome, name.DetailReason));
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }

    [Fact]
    public async Task With_the_reading_service_unavailable_no_detail_is_established()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            factory.Processing.NoAnswer[typeof(Kyc.API.DTOs.Processing.DocumentAnalyzeResponse)] = "UNAVAILABLE";
            var (id, c) = await StartAsync();
            await PageAsync(c, id, PanFront);
            Assert.Contains("DETAILS_FIELD_UNCERTAIN", await DetailBlockersAsync(id));
        }
        finally { factory.Processing.NoAnswer.Clear(); await ResetDefaultAsync(admin); }
    }

    [Fact]
    public async Task Details_follow_the_replacement_and_nothing_of_the_old_document_counts()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            // A complete PAN with good details, then asked for again by a reviewer and replaced by an Aadhaar front only.
            factory.Processing.AnalyzeDocumentType = "PAN";
            var (id, c) = await StartAsync();
            await PageAsync(c, id, PanFront);
            (await c.CaptureAsync(id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
            var state = await (await c.GetAsync($"/api/kyc/sessions/{id}")).ReadAsync<SessionStateDto>();
            if (state.Status == SessionStatus.IN_PROGRESS) await c.PostAsJsonAsync($"/api/kyc/sessions/{id}/process", new { });
            Assert.Empty(await DetailBlockersAsync(id));

            (await admin.PostAsJsonAsync($"/api/reviews/{id}/actions", new ReviewActionRequest(ReviewAction.REQUEST_INFO,
                "Synthetic recapture.", RecaptureTarget.DOCUMENT, "Send the document again."), ApiHelpers.Json)).EnsureSuccessStatusCode();
            Assert.Contains("DETAILS_FIELD_UNCERTAIN", await DetailBlockersAsync(id)); // the old reading no longer speaks
            Assert.All((await ReadingsAsync(admin, id)).SelectMany(r => r.Fields), f => Assert.Null(f.DetailOutcome));

            await PageAsync(c, id, AadhaarFront);
            Assert.Contains("DETAILS_FIELD_UNCERTAIN", await DetailBlockersAsync(id));
            Assert.All(await ReadingsAsync(admin, id), r => Assert.Null(r.DetailRuleset));
        }
        finally { await ResetDefaultAsync(admin); }
    }

    [Theory]
    [InlineData(AadhaarFront, AadhaarBack, "AADHAAR", new string[0])]
    [InlineData(PassportInfo, PassportAddress, "PASSPORT", new[] { "DETAILS_CHECK_UNCERTAIN", "DETAILS_FIELD_MISSING" })]
    public async Task Two_page_routes_are_judged_by_their_own_fields(byte first, byte second, string type, string[] expected)
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            factory.Processing.AnalyzeDocumentType = type;
            var (id, c) = await StartAsync();
            await PageAsync(c, id, first);
            await PageAsync(c, id, second, "additional");
            // The test double reads no surname or nationality, and its passport values were not compared with a machine-readable zone.
            var blockers = await DetailBlockersAsync(id);
            Assert.Superset(expected.ToHashSet(), blockers.ToHashSet());
            if (expected.Length == 0) Assert.Empty(blockers);
        }
        finally { await ResetDefaultAsync(admin); }
    }

    private static async Task CapturePanAsync(HttpClient c, Guid id)
    {
        var form = new MultipartFormDataContent { { new StringContent("0"), "expectedAttempt" } };
        var file = new ByteArrayContent(ApiHelpers.Jpeg()); file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "p.jpg");
        var r = await c.PostAsync($"/api/kyc/sessions/{id}/requirements/PAN_DOC/sides/FRONT/capture", form);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    }

    private async Task<HttpClient> PublishPanAsync(params string[] requiredFields)
    {
        var admin = await AdminAsync();
        var code = "DV_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Details {code}", "t"))).ReadAsync<WorkflowVersionDto>();
        var requirement = new RequirementInput("PAN_DOC", "PAN", RequiredDocumentType.PAN, true, 1, null, null, null, null, true, 2, null,
            requiredFields.ToList(), null, [new RequirementSideInput("FRONT", "Front", null, 1, true)]);
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest([requirement]), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await SucceededAsync(admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null)))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    [Fact]
    public async Task A_session_is_judged_by_the_fields_of_the_version_it_started_on()
    {
        ResetFake();
        factory.Processing.AnalyzeFollowHint = true;
        var admin = await PublishPanAsync();
        try
        {
            var (plain, a) = await StartAsync();
            await PublishPanAsync("fatherName"); // a later version asks for more
            var (strict, b) = await StartAsync();
            foreach (var (id, c) in new[] { (plain, a), (strict, b) })
                await CapturePanAsync(c, id);

            Assert.Empty(await DetailBlockersAsync(plain));
            Assert.Contains("DETAILS_FIELD_MISSING", await DetailBlockersAsync(strict));
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_session_without_requirements_is_unchanged()
    {
        ResetFake();
        var admin = await AdminAsync();
        await ResetDefaultAsync(admin);
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var legacy = defs.Single(d => d.Code == DefaultWorkflow.Code);
        (await admin.PostAsync($"/api/workflows/definitions/{legacy.Id}/default", null)).EnsureSuccessStatusCode();
        try
        {
            var (id, c) = await StartAsync();
            (await c.CaptureAsync(id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
            Assert.Empty(await DetailBlockersAsync(id));
            Assert.All(await ReadingsAsync(admin, id), r => Assert.Null(r.DetailRuleset));
        }
        finally { await ResetDefaultAsync(admin); }
    }

    // exceptions over detail blockers

    private const string NameFinding = "DETAILS_FIELD_UNCERTAIN:IDENTITY_DOCUMENT:name";

    /// <summary>A routed PAN case waiting for review whose name was read with too little confidence.</summary>
    private async Task<(Guid Id, HttpClient Applicant)> DoubtfulCaseInReviewAsync()
    {
        factory.Processing.AnalyzeDocumentType = "PAN";
        factory.Processing.AnalyzeAction = "MANUAL_REVIEW";
        var (id, c) = await StartAsync();
        await PageAsync(c, id, PanFront);
        (await c.CaptureAsync(id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
        var state = await (await c.GetAsync($"/api/kyc/sessions/{id}")).ReadAsync<SessionStateDto>();
        if (state.Status == SessionStatus.IN_PROGRESS) await c.PostAsJsonAsync($"/api/kyc/sessions/{id}/process", new { });
        return (id, c);
    }

    private static async Task<ReviewContextDto> ContextAsync(HttpClient staff, Guid id) =>
        await (await staff.GetAsync($"/api/reviews/{id}/decision")).ReadAsync<ReviewContextDto>();

    private static async Task RefusedAsync(HttpResponseMessage r, string code)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.False(r.IsSuccessStatusCode, body);
        Assert.True(body.Contains(code), body);
    }

    private async Task<HttpResponseMessage> DecideAsync(HttpClient approver, Guid id, ReviewAction action) =>
        await approver.ReviewAsync(id, action, evidence: action == ReviewAction.APPROVE_EXCEPTION ? await factory.CurrentEvidenceAsync(id) : null);

    // AD-11: which blockers take an exception. The policy is the product's own throughout.

    private static readonly string[] Assurance = ["NO_APPROVED_DOCUMENT_ROUTE", "PAD_NOT_PASSED", "FACE_MATCH_NOT_PASSED"];

    private static async Task<HttpResponseMessage> RawRequestAsync(HttpClient staff, Guid id, IEnumerable<string> excepted, Guid page) =>
        await staff.PostAsJsonAsync($"/api/reviews/{id}/actions", new
        {
            action = "REQUEST_EXCEPTION", comment = ReviewSupport.ExceptionRationale, reasonCategory = "POLICY_EXCEPTION",
            evidenceRefs = new[] { page }, exceptedBlockers = excepted,
        });

    private Task<Guid> FrontPageAsync(Guid id) => Scoped(s => s.GetRequiredService<KycDbContext>().CapturedEvidence
        .Where(e => e.KycSessionId == id && e.IsCurrent && e.EvidenceType == EvidenceType.DOCUMENT_FRONT).Select(e => e.Id).SingleAsync());

    private Task<string> ResultsAsync(Guid id) => Scoped(async s => string.Join(";", await s.GetRequiredService<KycDbContext>()
        .VerificationResults.Where(r => r.KycSessionId == id).OrderBy(r => r.Id).Select(r => r.CheckType + ":" + r.Status).ToListAsync()));

    [Fact]
    public async Task On_a_real_case_no_request_gets_past_the_assurance_blockers_however_it_is_put()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            var (id, applicant) = await DoubtfulCaseInReviewAsync();
            var context = await ContextAsync(admin, id);
            Assert.All(Assurance, code => Assert.Contains(context.Blockers, b => b.Code == code && !b.ExceptionPermitted));
            // The one eligible detail is offered as such; coarse codes that could hide an assurance control are not.
            Assert.True(context.Blockers.Single(b => b.Id == NameFinding).ExceptionPermitted);
            Assert.All(context.Blockers.Where(b => b.Code is "CHECK_NOT_PASSED" or "DOCUMENT_NOT_VERIFIED" or "SIMULATED_CHECK"),
                b => Assert.False(b.ExceptionPermitted));
            Assert.All(context.Blockers.Where(b => !b.Code.StartsWith("DETAILS_")), b => Assert.False(b.ExceptionPermitted));
            Assert.Equal(context.Blockers.Where(b => !b.ExceptionPermitted).Select(b => b.Id), context.NoException);

            var all = context.Blockers.Select(b => b.Id).ToList();
            var page = await FrontPageAsync(id);
            var results = await ResultsAsync(id);
            foreach (var asked in new List<string>[]
            {
                all, [NameFinding], [NameFinding, "PAD_NOT_PASSED"], ["PAD_NOT_PASSED"], ["SOMETHING_UNKNOWN"], [],
            })
                await RefusedAsync(await RawRequestAsync(admin, id, asked, page), "NON_WAIVABLE_CONTROL");

            var after = await ContextAsync(admin, id);
            Assert.True(after is { PendingException: null, Exception: null });
            // Nothing is pending, so an approver has no standing on the case at all.
            await RefusedAsync(await DecideAsync(await factory.ApproverAsync(), id, ReviewAction.APPROVE_EXCEPTION), "FORBIDDEN");
            await RefusedAsync(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: [page]), "EXCEPTION_REQUIRED");
            Assert.Equal(results, await ResultsAsync(id));
            Assert.Empty((await (await admin.GetAsync($"/api/reviews/{id}")).ReadAsync<List<ReviewRecordDto>>()));
            Assert.Equal(6, await Scoped(s => s.GetRequiredService<KycDbContext>().AdminAuditLogs
                .CountAsync(a => a.EntityId == id.ToString() && a.Action == "REVIEW_ACTION_REFUSED" && a.NewValue!.Contains("NON_WAIVABLE_CONTROL"))));
            Assert.False((await (await applicant.GetAsync($"/api/kyc/sessions/{id}/result")).ReadAsync<KycResultDto>()).ApprovedByException);
            (await admin.RejectAsync(id)).EnsureSuccessStatusCode();
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }

    /// <summary>
    /// A request that was allowed when made (here by substituting the doubles, as a request from before AD-11 would be) is
    /// judged again at the second approval, on what blocks then.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_second_approval_judges_eligibility_again(bool requestHidTheAssuranceBlockers)
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            var (id, _) = await DoubtfulCaseInReviewAsync();
            Doubles(assuranceSatisfied: requestHidTheAssuranceBlockers, permitEverything: !requestHidTheAssuranceBlockers);
            (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
            Doubles();
            await RefusedAsync(await DecideAsync(await factory.ApproverAsync(), id, ReviewAction.APPROVE_EXCEPTION),
                requestHidTheAssuranceBlockers ? "EXCEPTION_CHECKS_CHANGED" : "NON_WAIVABLE_CONTROL");
            var context = await ContextAsync(admin, id);
            Assert.NotNull(context.PendingException);
            Assert.Equal("REQUESTED", context.Exception!.State);
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }

    // The permitted path. Assurance cannot pass in this build, so the gate double reports only the detail blockers, as it would
    // if every other control had passed.

    [Fact]
    public async Task An_eligible_detail_exception_is_recorded_separately_and_rewrites_nothing()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            var (id, applicant) = await DoubtfulCaseInReviewAsync();
            Doubles(assuranceSatisfied: true);
            var context = await ContextAsync(admin, id);
            Assert.All(context.Blockers, b => Assert.True(b.ExceptionPermitted, b.Id));
            Assert.Contains("LOW_CONFIDENCE", context.Blockers.Single(b => b.Id == NameFinding).Detail);
            var all = context.Blockers.Select(b => b.Id).ToList();

            await RefusedAsync(await factory.RequestExceptionAsync(admin, id, excepted: []), "EXCEPTION_SCOPE_INCOMPLETE");
            await RefusedAsync(await factory.RequestExceptionAsync(admin, id, excepted: [.. all, "PAD_NOT_PASSED"]), "EXCEPTION_SCOPE_UNKNOWN");

            var results = await ResultsAsync(id);
            (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
            await RefusedAsync(await DecideAsync(admin, id, ReviewAction.APPROVE_EXCEPTION), "FORBIDDEN"); // the requester
            var approver = await factory.ApproverAsync();
            (await DecideAsync(approver, id, ReviewAction.APPROVE_EXCEPTION)).EnsureSuccessStatusCode();
            await RefusedAsync(await DecideAsync(approver, id, ReviewAction.APPROVE_EXCEPTION), "NOT_AWAITING_REVIEW");

            var after = await ContextAsync(admin, id);
            Assert.Equal("APPROVED", after.Exception!.State);
            Assert.Contains(after.Exception.Blockers, b => b.Code == "DETAILS_FIELD_UNCERTAIN" && b.Explanation.Contains("/ Name: LOW_CONFIDENCE"));
            Assert.DoesNotContain(after.Events, e => e.CheckType?.StartsWith("DETAILS_") == true && e.Outcome == Kyc.API.Contracts.V1.CheckOutcome.PASSED);
            Assert.Equal(results, await ResultsAsync(id));
            var history = await (await admin.GetAsync($"/api/reviews/{id}")).ReadAsync<List<ReviewRecordDto>>();
            Assert.Equal([ReviewAction.REQUEST_EXCEPTION, ReviewAction.APPROVE_EXCEPTION], history.Select(h => h.Action));
            Assert.Equal(2, history.Select(h => h.ReviewerName).Distinct().Count());
            Assert.True((await (await applicant.GetAsync($"/api/kyc/sessions/{id}/result")).ReadAsync<KycResultDto>()).ApprovedByException);

            // Without the double, the product's gate still blocks the case: the exception satisfied nothing.
            Doubles();
            var real = await BlockersAsync(id);
            Assert.All(Assurance, code => Assert.Contains(code, real));
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }

    [Fact]
    public async Task A_refused_exception_leaves_the_blockers_standing()
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            var (id, applicant) = await DoubtfulCaseInReviewAsync();
            Doubles(assuranceSatisfied: true);
            (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
            var approver = await factory.ApproverAsync();
            (await DecideAsync(approver, id, ReviewAction.REFUSE_EXCEPTION)).EnsureSuccessStatusCode();
            var context = await ContextAsync(admin, id);
            Assert.Equal("REFUSED", context.Exception!.State);
            Assert.Contains(context.Blockers, b => b.Id == NameFinding);
            await RefusedAsync(await DecideAsync(approver, id, ReviewAction.APPROVE_EXCEPTION), "NO_EXCEPTION_PENDING");
            Assert.False((await (await applicant.GetAsync($"/api/kyc/sessions/{id}/result")).ReadAsync<KycResultDto>()).ApprovedByException);
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }

    [Theory]
    [InlineData("finding", "EXCEPTION_CHECKS_CHANGED")]
    [InlineData("image", "EXCEPTION_EVIDENCE_SUPERSEDED")]
    public async Task A_request_does_not_carry_over_to_anything_it_was_not_made_on(string change, string code)
    {
        var admin = await RoutedDefaultAsync();
        try
        {
            var (id, _) = await DoubtfulCaseInReviewAsync();
            Doubles(assuranceSatisfied: true);
            // Cites the document page only, so that the image change below is one the request never cited.
            var page = await Scoped(s => s.GetRequiredService<KycDbContext>().CapturedEvidence
                .Where(e => e.KycSessionId == id && e.IsCurrent && e.EvidenceType == EvidenceType.DOCUMENT_FRONT).Select(e => e.Id).SingleAsync());
            (await factory.RequestExceptionAsync(admin, id, evidence: [page])).EnsureSuccessStatusCode();
            await Scoped(async s =>
            {
                var db = s.GetRequiredService<KycDbContext>();
                if (change == "finding")
                {
                    var field = await db.DocumentOcrFields.SingleAsync(f => f.FieldName == "panNumber"
                        && db.DocumentOcrResults.Any(r => r.Id == f.DocumentOcrResultId && r.KycSessionId == id && r.IsCurrent));
                    field.ValidationStatus = "INVALID_FORMAT";
                }
                else
                {
                    // A newer selfie takes the place of the one held when the request was made.
                    var selfie = await db.CapturedEvidence.SingleAsync(e => e.KycSessionId == id && e.IsCurrent && e.EvidenceType == EvidenceType.SELFIE);
                    var newer = (CapturedEvidence)db.Entry(selfie).CurrentValues.ToObject();
                    newer.Id = Guid.NewGuid();
                    newer.Attempt = selfie.Attempt + 1;
                    selfie.IsCurrent = false;
                    await db.SaveChangesAsync();
                    db.CapturedEvidence.Add(newer);
                }
                return await db.SaveChangesAsync();
            });
            await RefusedAsync(await DecideAsync(await factory.ApproverAsync(), id, ReviewAction.APPROVE_EXCEPTION), code);
            Assert.Equal("REQUESTED", (await ContextAsync(admin, id)).Exception!.State);
        }
        finally { ResetFake(); await ResetDefaultAsync(admin); }
    }
}

/// <summary>Switches for the two test doubles. Both off is the product as it is.</summary>
public sealed class AssuranceToggles
{
    /// <summary>The gate reports only the document-detail blockers, as if every assurance control had passed.</summary>
    public bool AssuranceSatisfied { get; set; }
    public bool PermitEverything { get; set; }
}

public sealed class AssuranceDoubleFactory : KycApiFactory
{
    public AssuranceToggles Toggles { get; } = new();
    protected override bool RoutingOpened => true; // one flow here is routed

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.Replace(ServiceDescriptor.Scoped<IAutomatedApprovalGate>(sp => new Gate(sp.GetRequiredService<AutomatedApprovalGate>(), Toggles)));
            s.Replace(ServiceDescriptor.Singleton<IExceptionEligibility>(new Eligibility(Toggles)));
        });
    }

    private sealed class Gate(AutomatedApprovalGate real, AssuranceToggles toggles) : IAutomatedApprovalGate
    {
        public async Task<IReadOnlyList<string>> BlockersAsync(Guid sessionId, CancellationToken ct)
        {
            var all = await real.BlockersAsync(sessionId, ct);
            return toggles.AssuranceSatisfied ? all.Where(b => b.StartsWith("DETAILS_", StringComparison.Ordinal)).ToList() : all;
        }
    }

    private sealed class Eligibility(AssuranceToggles toggles) : IExceptionEligibility
    {
        public bool Permits(DetailFinding? finding) => toggles.PermitEverything || new ExceptionEligibility().Permits(finding);
    }
}
