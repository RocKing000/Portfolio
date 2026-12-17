using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>Phase 5, stage 4: applicant requirement capture, progress, ordering, alternatives, attempts and concurrency over the real API.</summary>
public partial class RequirementCaptureTests(ExceptionMechanicsFactory factory) : IClassFixture<ExceptionMechanicsFactory>
{
    private static RequirementSideInput S(string key, int seq, bool req = true) => new(key, key, null, seq, req);

    private static RequirementInput R(string key, RequiredDocumentType type, int order, string? group = null, int max = 2, bool recapture = true,
        bool required = true, params string[] sides) => new(key, key, type, required, order, null, group, null, null, recapture, max, null, null, null,
        (sides.Length > 0 ? sides : type == RequiredDocumentType.PASSPORT ? ["INFO_PAGE", "ADDRESS_PAGE"] : type is RequiredDocumentType.PAN ? ["FRONT"] : ["FRONT", "BACK"])
            .Select((k, i) => S(k, i + 1)).ToList());

    private async Task<HttpClient> AdminAsync() => await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    /// <summary>Publishes a workflow with the given requirements and makes it the default for new sessions. Call <see cref="ResetAsync"/> afterwards.</summary>
    private async Task<WorkflowVersionDto> UseWorkflowAsync(HttpClient admin, params RequirementInput[] reqs)
    {
        factory.Processing.AnalyzeFollowHint = true; // Stage 5: the fake reads a document that matches each requirement's expected type
        var code = "S4_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Stage 4 {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        var set = await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest(reqs), ApiHelpers.Json);
        Assert.True(set.IsSuccessStatusCode, await set.Content.ReadAsStringAsync());
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return published;
    }

    private static async Task ResetAsync(HttpClient admin)
    {
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    /// <summary>Creates a session on the current default workflow and starts it (the journey reaches Document Capture).</summary>
    private async Task<(SessionStateDto State, HttpClient Client)> StartedAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        var started = await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>();
        return (started, client);
    }

    private static async Task<RequirementsOverviewDto> OverviewAsync(HttpClient c, Guid id) =>
        await (await c.GetAsync($"/api/kyc/sessions/{id}/requirements")).ReadAsync<RequirementsOverviewDto>();

    private static Task<HttpResponseMessage> CapReqAsync(HttpClient c, Guid id, string req, string side, int? expectedAttempt, byte[]? bytes = null,
        IDictionary<string, string>? extra = null)
    {
        var form = new MultipartFormDataContent();
        if (expectedAttempt is { } a) form.Add(new StringContent(a.ToString()), "expectedAttempt");
        var file = new ByteArrayContent(bytes ?? ApiHelpers.Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        foreach (var kv in extra ?? new Dictionary<string, string>()) form.Add(new StringContent(kv.Value), kv.Key);
        return c.PostAsync($"/api/kyc/sessions/{id}/requirements/{req}/sides/{side}/capture", form);
    }

    private static async Task<RequirementCaptureResultDto> OkAsync(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return await r.ReadAsync<RequirementCaptureResultDto>();
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage r, HttpStatusCode expected)
    {
        Assert.Equal(expected, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var c) ? c.GetString()! : doc.RootElement.ToString();
    }

    private async Task<T> WithDbAsync<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private static Task<HttpResponseMessage> CheckAsync(HttpClient c, Guid id, string? requirement, string? side, bool selfie = false)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(ApiHelpers.Jpeg());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "frame.jpg");
        if (requirement is not null) form.Add(new StringContent(requirement), "requirementKey");
        if (side is not null) form.Add(new StringContent(side), "sideKey");
        form.Add(new StringContent(selfie ? "true" : "false"), "selfie");
        return c.PostAsync($"/api/kyc/sessions/{id}/capture-check", form);
    }

    [Fact]
    public async Task The_automatic_capture_check_takes_the_expected_page_from_the_server_and_stores_nothing()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PASSPORT_DOC", RequiredDocumentType.PASSPORT, 1));
        try
        {
            var (state, client) = await StartedAsync();
            var key = "PASSPORT_DOC";
            var sides = Item(await OverviewAsync(client, state.Id), key).Sides.Select(s => s.SideKey).ToList();
            var eventsBefore = await WithDbAsync(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == state.Id));

            factory.Processing.CaptureIssues = ["BLURRY"];
            var notReady = await (await CheckAsync(client, state.Id, key, sides[0])).ReadAsync<CaptureCheckDto>();
            Assert.False(notReady.Ready);
            Assert.Equal(["BLURRY"], notReady.Issues);
            Assert.Equal(("PASSPORT", true), (factory.Processing.LastCaptureCheck!.DocumentType, factory.Processing.LastCaptureCheck.PrimarySide));

            factory.Processing.CaptureIssues = [];
            Assert.True((await (await CheckAsync(client, state.Id, key, sides[^1])).ReadAsync<CaptureCheckDto>()).Ready);
            Assert.Equal(sides.Count == 1, factory.Processing.LastCaptureCheck!.PrimarySide);

            // Unknown pages, other people's sessions and the wrong stage are refused.
            Assert.Equal(HttpStatusCode.BadRequest, (await CheckAsync(client, state.Id, key, "NOT_A_SIDE")).StatusCode);
            Assert.False((await CheckAsync(factory.CreateClient(), state.Id, key, sides[0])).IsSuccessStatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await CheckAsync(client, state.Id, null, null, selfie: true)).StatusCode);

            // A check is not a capture: no image, no attempt, no event.
            Assert.Equal(0, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id)));
            Assert.Equal(eventsBefore, await WithDbAsync(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == state.Id)));
            Assert.All(Item(await OverviewAsync(client, state.Id), key).Sides, s => Assert.Equal(0, s.AttemptsUsed));
        }
        finally
        {
            factory.Processing.CaptureIssues = [];
            await ResetAsync(admin);
        }
    }

    private static readonly Dictionary<string, string> Manual = new() { ["captureMethod"] = "MANUAL_FALLBACK" };

    [Fact]
    public async Task The_manual_shutter_is_checked_by_the_server_and_an_unreadable_document_ends_with_a_person()
    {
        var admin = await AdminAsync();
        await UseWorkflowAsync(admin, R("PAN_DOC", RequiredDocumentType.PAN, 1, max: 3));
        try
        {
            var (state, client) = await StartedAsync();
            Task<HttpResponseMessage> Shot(int attempt) => CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", attempt, extra: Manual);
            Task<int> Evidence() => WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id));

            // A wrong document or a poor picture is refused, with nothing stored and no attempt used.
            foreach (var issue in new[] { "WRONG_DOCUMENT", "BLURRY" })
            {
                factory.Processing.CaptureIssues = [issue];
                Assert.Equal("CAPTURE_NOT_USABLE", await ErrorCodeAsync(await Shot(0), HttpStatusCode.Conflict));
            }
            // Without the check service the manual photo is not taken on trust.
            factory.Processing.CaptureIssues = [];
            factory.Processing.Outcome = "UNAVAILABLE";
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Shot(0)).StatusCode);
            factory.Processing.Outcome = null!;
            Assert.Equal(HttpStatusCode.BadRequest, (await CapReqAsync(client, state.Id, "PAN_DOC", "FRONT", 0,
                extra: new Dictionary<string, string> { ["captureMethod"] = "TRUSTED" })).StatusCode);
            Assert.Equal(0, await Evidence());

            // Unreadable: kept as it is and held for a person at once; the applicant is not asked to retake it.
            factory.Processing.CaptureIssues = ["DOCUMENT_NOT_RECOGNISED"];
            var last = await OkAsync(await Shot(0));
            Assert.Equal("UNVERIFIED", last.Requirements.Requirements.Single().State);

            Assert.True(last.Session.ManualReviewRequired);
            Assert.NotEqual(SessionStatus.COMPLETED, last.Session.Status);
            Assert.NotEqual(SessionStatus.FAILED, last.Session.Status);
            Assert.Equal(StationKey.SELFIE_CAPTURE, last.Session.CurrentStation);
            Assert.Equal(1, await Evidence());
            // Nothing was read, so no value was produced.
            Assert.Equal(0, await WithDbAsync(db => db.DocumentOcrResults.CountAsync(x => x.KycSessionId == state.Id)));
            var events = await WithDbAsync(db => db.KycSessionEvents.Where(e => e.KycSessionId == state.Id).Select(e => e.EventType).ToListAsync());
            Assert.Single(events, e => e == KycEventType.CAPTURE_MANUAL_FALLBACK);
        }
        finally
        {
            factory.Processing.Outcome = null!;
            factory.Processing.CaptureIssues = [];
            factory.Processing.ResetAnalyze();
            await ResetAsync(admin);
        }
    }

    private static RequirementItemDto Item(RequirementsOverviewDto o, string key) => o.Requirements.Single(r => r.Key == key);

    // legacy stays legacy

    [Fact]
    public async Task Legacy_session_has_no_requirements_no_progress_rows_and_keeps_the_front_back_flow()
    {
        var admin = await AdminAsync();
        await ResetAsync(admin);
        await using var _ = await factory.UseLegacyWorkflowAsync(); // a session started before the requirements workflows
        var (state, client) = await StartedAsync();
        Assert.False(state.UsesRequirements);
        Assert.Equal(EvidenceType.DOCUMENT_FRONT, state.ExpectedCapture);

        var overview = await OverviewAsync(client, state.Id);
        Assert.False(overview.UsesRequirements);
        Assert.Empty(overview.Requirements);
        Assert.Equal(0, await WithDbAsync(db => db.SessionRequirementProgress.CountAsync(p => p.KycSessionId == state.Id)));

        var refused = await CapReqAsync(client, state.Id, "AADHAAR_ID", "FRONT", 0);
        Assert.Equal("REQUIREMENTS_NOT_ENABLED", await ErrorCodeAsync(refused, HttpStatusCode.Conflict));

        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
    }

    // initialisation and snapshot authority

    [Fact]
    public async Task Requirements_session_initialises_one_progress_row_per_side_idempotently()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1), R("PAN_ID", RequiredDocumentType.PAN, 2));
            var (state, client) = await factory.NewSessionAsync();
            Assert.True(state.UsesRequirements);
            Assert.Null(state.ExpectedCapture);

            async Task<List<SessionRequirementProgress>> RowsAsync() =>
                await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == state.Id).ToListAsync());
            var rows = await RowsAsync();
            Assert.Equal(3, rows.Count);
            Assert.Equal(new[] { "AADHAAR_ID/BACK", "AADHAAR_ID/FRONT", "PAN_ID/FRONT" }, rows.Select(r => $"{r.RequirementKey}/{r.SideKey}").Order());
            Assert.All(rows, r => { Assert.Equal(RequirementSideStatus.PENDING, r.Status); Assert.Equal(0, r.AttemptsUsed); });

            // Reading the overview repeatedly, even concurrently, never duplicates rows or resets anything.
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => OverviewAsync(client, state.Id)));
            Assert.Equal(3, (await RowsAsync()).Count);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Existing_session_keeps_its_snapshot_when_the_default_workflow_changes()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1));
            var (state, client) = await StartedAsync();
            // The default now changes to a different requirement set; the running session must not notice.
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1));
            var overview = await OverviewAsync(client, state.Id);
            Assert.Equal(["AADHAAR_ID"], overview.Requirements.Select(r => r.Key));
            Assert.Equal("AADHAAR_ID", overview.Next!.RequirementKey);
            Assert.Equal("REQUIREMENT_NOT_IN_WORKFLOW", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0), HttpStatusCode.Conflict));
        }
        finally { await ResetAsync(admin); }
    }

    // happy path, ordering, evidence

    [Fact]
    public async Task Full_requirements_journey_is_server_driven_and_evidence_is_associated_with_requirement_and_side()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1), R("PAN_ID", RequiredDocumentType.PAN, 2));
            var (state, client) = await StartedAsync();
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, state.CurrentStation);

            var o = await OverviewAsync(client, state.Id);
            Assert.True(o.CaptureOpen);
            Assert.Equal(new("AADHAAR_ID", "AADHAAR_ID", "FRONT", "FRONT", false), o.Next);

            var r1 = await OkAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            Assert.Equal(new("AADHAAR_ID", "AADHAAR_ID", "BACK", "BACK", false), r1.Requirements.Next);
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r1.Session.CurrentStation);

            var r2 = await OkAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "BACK", 0));
            Assert.Equal("PAN_ID", r2.Requirements.Next!.RequirementKey);
            Assert.Equal("COMPLETE", Item(r2.Requirements, "AADHAAR_ID").State);

            var r3 = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.True(r3.Requirements.Satisfied);
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, r3.Session.CurrentStation); // Document Capture station completed by the requirement engine
            Assert.Null(r3.Requirements.Next);
            Assert.False(r3.Requirements.CaptureOpen);

            // Evidence and progress agree, per requirement and side.
            var (evidence, progress) = await WithDbAsync(async db => (
                await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == state.Id).ToListAsync(),
                await db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == state.Id).ToListAsync()));
            Assert.Equal(3, evidence.Count);
            foreach (var p in progress)
            {
                var ev = evidence.Single(e => e.RequirementKey == p.RequirementKey && e.SideKey == p.SideKey && e.IsCurrent);
                Assert.Equal(p.CurrentEvidenceId, ev.Id);
                Assert.Equal(1, p.AttemptsUsed);
                Assert.Equal(RequirementSideStatus.CAPTURED, p.Status);
            }
            Assert.Equal(["AADHAAR", "AADHAAR", "PAN"], progress.OrderBy(p => p.RequirementKey).ThenBy(p => p.SideKey).Select(p => p.ExpectedDocumentType));

            // The documents station chain moves on; the selfie stays outside the document requirements.
            var after = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
            Assert.True(after.CurrentStation is StationKey.SELFIE_CAPTURE or StationKey.DOCUMENT_VERIFICATION or StationKey.BIOMETRIC_VERIFICATION);
            if (after.ExpectedCapture == EvidenceType.SELFIE)
                (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
            Assert.Equal(3, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.RequirementKey != null)));
            Assert.Equal(1, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.EvidenceType == EvidenceType.SELFIE)));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Order_is_enforced_by_the_server_across_requirements_and_sides_and_rejections_leave_nothing_behind()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1), R("PAN_ID", RequiredDocumentType.PAN, 2));
            var (state, client) = await StartedAsync();

            Assert.Equal("REQUIREMENT_OUT_OF_ORDER", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0), HttpStatusCode.Conflict));
            Assert.Equal("WRONG_SIDE_ORDER", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "BACK", 0), HttpStatusCode.Conflict));
            Assert.Equal("REQUIREMENT_NOT_IN_WORKFLOW", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "DL_ID", "FRONT", 0), HttpStatusCode.Conflict));
            Assert.Equal("SIDE_NOT_IN_REQUIREMENT", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "INFO_PAGE", 0), HttpStatusCode.Conflict));

            Assert.Equal(0, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id)));
            var rows = await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == state.Id).ToListAsync());
            Assert.All(rows, r => { Assert.Equal(0, r.AttemptsUsed); Assert.Equal(RequirementSideStatus.PENDING, r.Status); });

            // Each rejection is audited (no document content, identifiers or paths in the event).
            var events = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/events")).ReadAsync<List<SessionEventDto>>();
            Assert.Equal(4, events.Count(e => e.EventType == KycEventType.REQUIREMENT_CAPTURE_REJECTED));
            Assert.Contains(events, e => e.EventType == KycEventType.REQUIREMENT_PROGRESS_INITIALIZED);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Client_supplied_type_or_flags_are_ignored_and_the_legacy_endpoint_is_closed_for_documents()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1));
            var (state, client) = await StartedAsync();
            // Extra form fields claiming another type, order or mandatory flag change nothing.
            var extra = new Dictionary<string, string> { ["documentType"] = "PASSPORT", ["captureType"] = "SELFIE", ["isRequired"] = "false", ["order"] = "9" };
            var r = await OkAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "FRONT", 0, extra: extra));
            Assert.Equal(RequiredDocumentType.AADHAAR, Item(r.Requirements, "AADHAAR_ID").DocumentType);
            var type = await WithDbAsync(db => db.CapturedEvidence.Where(e => e.KycSessionId == state.Id).Select(e => e.EvidenceType).SingleAsync());
            Assert.Equal(EvidenceType.DOCUMENT_FRONT, type);

            var legacy = await client.LegacyCaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK); // the route itself, not the adapter
            Assert.Equal("REQUIREMENT_CAPTURE_REQUIRED", await ErrorCodeAsync(legacy, HttpStatusCode.Conflict));
            Assert.Equal(1, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id)));
        }
        finally { await ResetAsync(admin); }
    }

    // token and session isolation

    [Fact]
    public async Task Requirement_endpoints_need_the_sessions_own_token()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1));
            var (a, clientA) = await StartedAsync();
            var (b, clientB) = await StartedAsync();

            // Anonymous, and another session's token, are refused identically.
            var anon = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Forbidden, (await anon.GetAsync($"/api/kyc/sessions/{a.Id}/requirements")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await CapReqAsync(anon, a.Id, "AADHAAR_ID", "FRONT", 0)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await CapReqAsync(clientB, a.Id, "AADHAAR_ID", "FRONT", 0)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await clientB.GetAsync($"/api/kyc/sessions/{a.Id}/requirements")).StatusCode);
            Assert.Equal(0, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == a.Id)));

            // B's evidence never lands in A.
            await OkAsync(await CapReqAsync(clientB, b.Id, "AADHAAR_ID", "FRONT", 0));
            Assert.Equal(0, await WithDbAsync(db => db.SessionRequirementProgress.CountAsync(p => p.KycSessionId == a.Id && p.AttemptsUsed > 0)));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Overview_exposes_no_paths_keys_or_text()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1));
            var (state, client) = await StartedAsync();
            await OkAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            var json = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/requirements")).Content.ReadAsStringAsync();
            var storageKey = await WithDbAsync(db => db.CapturedEvidence.Where(e => e.KycSessionId == state.Id).Select(e => e.StorageKey).SingleAsync());
            Assert.DoesNotContain(storageKey, json);
            foreach (var banned in new[] { "storageKey", "sha256", "ocr", "ocrText", "identifier", "path" })
                Assert.DoesNotContain(banned, json, StringComparison.OrdinalIgnoreCase);
        }
        finally { await ResetAsync(admin); }
    }

    // alternatives

    [Fact]
    public async Task One_alternative_satisfies_the_group_and_the_other_can_no_longer_be_captured()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, group: "PROOF"),
                R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF"), R("PAN_ID", RequiredDocumentType.PAN, 3));
            var (state, client) = await StartedAsync();

            // The applicant chooses the passport (the later alternative).
            await OkAsync(await CapReqAsync(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PASSPORT_ID", "ADDRESS_PAGE", 0));
            Assert.Equal("NOT_NEEDED", Item(r.Requirements, "AADHAAR_ID").State);
            Assert.Equal("COMPLETE", Item(r.Requirements, "PASSPORT_ID").State);
            Assert.Equal("PAN_ID", r.Requirements.Next!.RequirementKey);

            Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "FRONT", 0), HttpStatusCode.Conflict));
            var side = Item(r.Requirements, "AADHAAR_ID").Sides[0];
            Assert.False(side.CanCapture);
            Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", side.RefusalCode);

            var events = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/events")).ReadAsync<List<SessionEventDto>>();
            Assert.Contains(events, e => e.EventType == KycEventType.REQUIREMENT_ALTERNATIVE_SATISFIED);
            Assert.Contains(events, e => e.EventType == KycEventType.REQUIREMENT_COMPLETED);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Exhausting_one_alternative_leaves_the_other_available()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 1, group: "PROOF", max: 1, recapture: false),
                R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, group: "PROOF", sides: "FRONT"));
            var (state, client) = await StartedAsync();
            // The passport is captured but fails verification; with one attempt it cannot be retaken.
            factory.Processing.Outcome = "FAILURE";
            await OkAsync(await CapReqAsync(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PASSPORT_ID", "ADDRESS_PAGE", 0)); // both pages, then verification
            factory.Processing.Outcome = "SUCCESS";
            Assert.Equal("FAILED", Item(r.Requirements, "PASSPORT_ID").State);
            Assert.All(Item(r.Requirements, "PASSPORT_ID").Sides, side => Assert.False(side.CanCapture));
            Assert.False(r.Requirements.Blocked);
            Assert.Equal("VOTER_ID", r.Requirements.Next!.RequirementKey);

            var done = await OkAsync(await CapReqAsync(client, state.Id, "VOTER_ID", "FRONT", 0));
            Assert.True(done.Requirements.Satisfied);
        }
        finally { factory.Processing.Outcome = "SUCCESS"; await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_document_that_used_every_attempt_goes_to_a_person_unverified_instead_of_failing()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 1, recapture: false));
            var (state, client) = await StartedAsync();
            factory.Processing.Outcome = "FAILURE";
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            factory.Processing.Outcome = "SUCCESS";

            Assert.False(r.Session.IsTerminal);
            Assert.True(r.Session.ManualReviewRequired);
            Assert.Equal(StationKey.SELFIE_CAPTURE, r.Session.CurrentStation);
            var item = r.Requirements.Requirements.Single();
            Assert.Equal("UNVERIFIED", item.State);
            Assert.Equal("ATTEMPTS_EXHAUSTED", item.Sides[0].LastReasonCode);
            await WithDbAsync(async db =>
            {
                var unverified = await db.KycSessionEvents.SingleAsync(e => e.KycSessionId == state.Id && e.EventType == KycEventType.DOCUMENT_UNVERIFIED);
                Assert.Contains("\"cause\":\"ATTEMPTS_EXHAUSTED\"", unverified.DataJson);
                Assert.Contains("\"attemptsUsed\":1", unverified.DataJson);
                // Not a final decision: the evidence is kept for the reviewer.
                Assert.False(await db.CasePurges.AnyAsync(x => x.KycSessionId == state.Id));
                Assert.Equal(1, await db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.DeletedAt == null));
                return 0;
            });
            Assert.Equal("CAPTURE_NOT_EXPECTED", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 1), HttpStatusCode.Conflict));
        }
        finally { factory.Processing.Outcome = "SUCCESS"; await ResetAsync(admin); }
    }

    // attempts and recapture

    [Fact]
    public async Task Recapture_is_allowed_up_to_the_attempt_limit_then_exhausted_and_earlier_evidence_is_kept_but_superseded()
    {
        var admin = await AdminAsync();
        try
        {
            // Two requirements so that finishing the first does not end document capture.
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 2), R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2, sides: "FRONT"));
            var (state, client) = await StartedAsync();

            var first = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            var side = Item(first.Requirements, "PAN_ID").Sides.Single();
            Assert.Equal(1, side.AttemptsUsed);
            Assert.Equal(1, side.RemainingAttempts);
            Assert.True(side.CanCapture);
            Assert.True(side.IsRecapture);

            var second = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 1));
            Assert.Equal(0, Item(second.Requirements, "PAN_ID").Sides.Single().RemainingAttempts);

            var third = await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 2);
            Assert.Equal("ATTEMPTS_EXHAUSTED", await ErrorCodeAsync(third, HttpStatusCode.Conflict));

            var evidence = await WithDbAsync(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == state.Id).OrderBy(e => e.CapturedAt).ToListAsync());
            Assert.Equal(2, evidence.Count);                       // never physically deleted by a recapture
            Assert.False(evidence[0].IsCurrent);
            Assert.True(evidence[1].IsCurrent);
            Assert.Equal([1, 2], evidence.Select(e => e.Attempt));
            var row = await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking().SingleAsync(p => p.KycSessionId == state.Id && p.RequirementKey == "PAN_ID"));
            Assert.Equal(evidence[1].Id, row.CurrentEvidenceId);
            Assert.Equal(2, row.AttemptsUsed);

            var events = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/events")).ReadAsync<List<SessionEventDto>>();
            Assert.Contains(events, e => e.EventType == KycEventType.REQUIREMENT_RECAPTURE_REQUESTED);
            Assert.Contains(events, e => e.EventType == KycEventType.REQUIREMENT_ATTEMPTS_EXHAUSTED);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Recapture_is_refused_when_the_requirement_does_not_allow_it()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 1, recapture: false), R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2, sides: "FRONT"));
            var (state, client) = await StartedAsync();
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            var side = Item(r.Requirements, "PAN_ID").Sides.Single();
            Assert.False(side.CanCapture);
            Assert.Equal(0, side.RemainingAttempts);
            var code = await ErrorCodeAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 1), HttpStatusCode.Conflict);
            Assert.Contains(code, new[] { "RECAPTURE_NOT_ALLOWED", "ATTEMPTS_EXHAUSTED" });
        }
        finally { await ResetAsync(admin); }
    }

    // duplicates, replays and concurrency

    [Fact]
    public async Task A_replayed_or_delayed_duplicate_is_rejected_and_never_overwrites_the_capture()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 3), R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2, sides: "FRONT"));
            var (state, client) = await StartedAsync();
            await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            var evidenceBefore = await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == state.Id && p.RequirementKey == "PAN_ID").Select(p => p.CurrentEvidenceId).SingleAsync());

            // The same request again (expectedAttempt 0 is stale now).
            Assert.Equal("STALE_CAPTURE", await ErrorCodeAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0), HttpStatusCode.Conflict));
            var row = await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking().SingleAsync(p => p.KycSessionId == state.Id && p.RequirementKey == "PAN_ID"));
            Assert.Equal(evidenceBefore, row.CurrentEvidenceId);
            Assert.Equal(1, row.AttemptsUsed);
            Assert.Equal(1, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id)));

            // expectedAttempt is mandatory.
            Assert.Equal(HttpStatusCode.BadRequest, (await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", null)).StatusCode);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Concurrent_captures_of_the_same_side_produce_exactly_one_success_and_no_orphans()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 3), R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 2, sides: "FRONT"));
            var (state, client) = await StartedAsync();
            var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0)));
            Assert.Equal(1, responses.Count(r => r.IsSuccessStatusCode));
            Assert.All(responses.Where(r => !r.IsSuccessStatusCode), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));

            var evidence = await WithDbAsync(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == state.Id).ToListAsync());
            Assert.Single(evidence);
            Assert.True(evidence[0].IsCurrent);
            var row = await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking().SingleAsync(p => p.KycSessionId == state.Id && p.RequirementKey == "PAN_ID"));
            Assert.Equal(1, row.AttemptsUsed);
            Assert.Equal(evidence[0].Id, row.CurrentEvidenceId);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Concurrent_alternative_completion_lets_only_one_alternative_win()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("VOTER_ID", RequiredDocumentType.VOTER_ID, 1, group: "PROOF", sides: "FRONT"),
                R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, group: "PROOF"));
            var (state, client) = await StartedAsync();
            var responses = await Task.WhenAll(CapReqAsync(client, state.Id, "VOTER_ID", "FRONT", 0), CapReqAsync(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
            Assert.True(responses.Count(r => r.IsSuccessStatusCode) >= 1);
            // Whatever the interleaving, exactly one alternative holds a captured side.
            var captured = await WithDbAsync(db => db.SessionRequirementProgress.AsNoTracking()
                .Where(p => p.KycSessionId == state.Id && p.Status == RequirementSideStatus.CAPTURED).Select(p => p.RequirementKey).Distinct().ToListAsync());
            Assert.Single(captured);
            Assert.Equal(1, await WithDbAsync(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id)));
        }
        finally { await ResetAsync(admin); }
    }

    // refresh / resume

    [Fact]
    public async Task Progress_survives_refresh_a_new_client_with_the_same_token_sees_the_same_state()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1), R("PAN_ID", RequiredDocumentType.PAN, 2));
            var (state, client) = await StartedAsync();
            await OkAsync(await CapReqAsync(client, state.Id, "AADHAAR_ID", "FRONT", 0));

            var token = client.DefaultRequestHeaders.GetValues("X-KYC-Session-Token").Single();
            var fresh = factory.CreateClient();
            fresh.DefaultRequestHeaders.Add("X-KYC-Session-Token", token);
            var o = await OverviewAsync(fresh, state.Id);
            Assert.Equal("BACK", o.Next!.SideKey);
            Assert.Equal(1, Item(o, "AADHAAR_ID").Sides[0].AttemptsUsed);
            Assert.Equal(RequirementSideStatus.CAPTURED, Item(o, "AADHAAR_ID").Sides[0].Status);
            Assert.NotNull(Item(o, "AADHAAR_ID").Sides[0].EvidenceId);
        }
        finally { await ResetAsync(admin); }
    }

    // reviewer recapture

    [Fact]
    public async Task Reviewer_document_recapture_reopens_requirement_capture_with_a_fresh_attempt_allowance_and_keeps_old_evidence()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 1, recapture: false));
            var (state, client) = await StartedAsync();
            await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            factory.Processing.Outcome = "LOW_FACE";
            SessionStateDto s = state;
            for (var i = 0; i < 3; i++) s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
            factory.Processing.Outcome = "SUCCESS";
            Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);

            var reviewer = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
            var body = new { action = "REQUEST_INFO", comment = "Checked the evidence carefully", recaptureTarget = "DOCUMENT", applicantMessage = "Please capture your document again" };
            (await reviewer.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", body)).EnsureSuccessStatusCode();

            var o = await OverviewAsync(client, state.Id);
            Assert.True(o.CaptureOpen);
            var side = Item(o, "PAN_ID").Sides.Single();
            Assert.Equal(0, side.AttemptsUsed);                 // fresh allowance, although the requirement forbids ordinary recapture
            Assert.Equal(RequirementSideStatus.PENDING, side.Status);
            Assert.True(side.CanCapture);

            var again = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.True(again.Requirements.Satisfied);
            var evidence = await WithDbAsync(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == state.Id && e.RequirementKey == "PAN_ID").ToListAsync());
            Assert.Equal(2, evidence.Count);
            Assert.Single(evidence, e => e.IsCurrent);
        }
        finally { factory.Processing.Outcome = "SUCCESS"; await ResetAsync(admin); }
    }

    // verification retry and failure

    [Fact]
    public async Task A_failed_verification_sends_the_primary_requirement_back_to_recapture_with_attempts_left()
    {
        var admin = await AdminAsync();
        try
        {
            await UseWorkflowAsync(admin, R("PAN_ID", RequiredDocumentType.PAN, 1, max: 3));
            var (state, client) = await StartedAsync();
            factory.Processing.Outcome = "FAILURE";
            var r = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 0));
            factory.Processing.Outcome = "SUCCESS";
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);          // the existing retry returned to capture
            var side = Item(r.Requirements, "PAN_ID").Sides.Single();
            Assert.Equal(RequirementSideStatus.NEEDS_RECAPTURE, side.Status);
            Assert.True(side.CanCapture);
            // Stage 5: the reason is the requirement's own verification outcome (here the simulated outage of document detection).
            Assert.Equal("NO_DOCUMENT_DETECTED", side.LastReasonCode);
            Assert.True(r.Requirements.Next!.IsRecapture);

            var again = await OkAsync(await CapReqAsync(client, state.Id, "PAN_ID", "FRONT", 1));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, again.Session.CurrentStation);
        }
        finally { factory.Processing.Outcome = "SUCCESS"; await ResetAsync(admin); }
    }
}
