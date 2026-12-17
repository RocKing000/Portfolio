using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>Phase 5 stage 5 over the real API: every captured requirement is verified independently with its own expected type.</summary>
public class RequirementProcessingTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private FakeProcessingClient Fake => factory.Processing;

    private static RequirementInput R(string key, RequiredDocumentType type, int order, string? group = null, int max = 2, bool required = true, params string[] sides) =>
        new(key, key, type, required, order, null, group, null, null, true, max, null, null, null,
            (sides.Length > 0 ? sides : type == RequiredDocumentType.PASSPORT ? ["INFO_PAGE", "ADDRESS_PAGE"] : type is RequiredDocumentType.PAN ? ["FRONT"] : ["FRONT", "BACK"])
                .Select((k, i) => new RequirementSideInput(k, k, null, i + 1, true)).ToList());

    private async Task<HttpClient> UseAsync(params RequirementInput[] reqs)
    {
        Fake.ResetAnalyze();
        Fake.AnalyzeFollowHint = true; // the fake reads a document matching each requirement unless a test says otherwise
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var code = "S5_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Stage 5 {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest(reqs), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    private async Task ResetAsync(HttpClient admin)
    {
        Fake.ResetAnalyze();
        Fake.Outcome = "SUCCESS";
        Fake.AnalyzeDlValidTill = "2039-03-14";
        Fake.AnalyzeExpiryOverride = null;
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    private async Task<(SessionStateDto State, HttpClient Client)> StartedAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        return (await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>(), client);
    }

    private static Task<HttpResponseMessage> Cap(HttpClient c, Guid id, string req, string side, int attempt)
    {
        var form = new MultipartFormDataContent { { new StringContent(attempt.ToString()), "expectedAttempt" } };
        var file = new ByteArrayContent(ApiHelpers.Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        return c.PostAsync($"/api/kyc/sessions/{id}/requirements/{req}/sides/{side}/capture", form);
    }

    private static async Task<RequirementCaptureResultDto> Ok(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<RequirementCaptureResultDto>(body, ApiHelpers.Json)!;
    }

    private static async Task<RequirementsOverviewDto> Overview(HttpClient c, Guid id) =>
        await (await c.GetAsync($"/api/kyc/sessions/{id}/requirements")).ReadAsync<RequirementsOverviewDto>();

    private static RequirementItemDto Item(RequirementsOverviewDto o, string key) => o.Requirements.Single(r => r.Key == key);

    private async Task<T> Db<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private Task<List<DocumentOcrResult>> Results(Guid sessionId) =>
        Db(db => db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == sessionId).OrderBy(r => r.CreatedAt).ToListAsync());

    // routing and independence

    [Fact]
    public async Task Every_completed_requirement_is_processed_independently_with_its_own_expected_type_and_sides()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2));
        try
        {
            var (state, client) = await StartedAsync();
            var afterPan = await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.Equal(0, Fake.AnalyzeCalls);                                         // nothing is processed while a mandatory requirement is open
            Assert.Equal("CAPTURED", Item(afterPan.Requirements, "PAN_ID").ProcessingStatus);
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            Assert.Equal(0, Fake.AnalyzeCalls);                                         // a front-only Aadhaar is not "complete" when the back is required
            var done = await Ok(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 0));

            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, done.Session.CurrentStation);
            Assert.Equal(2, Fake.AnalyzeCalls);
            Assert.Equal(["AADHAAR", "PAN"], Fake.AnalyzeRequests.Select(r => r.DocumentTypeHint!).Order().ToArray()); // hints come from the snapshot
            Assert.Equal(1, Fake.AnalyzeRequests.Single(r => r.DocumentTypeHint == "PAN").Images.Count);
            Assert.Equal(["BACK", "FRONT"], Fake.AnalyzeRequests.Single(r => r.DocumentTypeHint == "AADHAAR").Images.Select(i => i.Side).Order().ToArray());

            var results = await Results(state.Id);
            Assert.Equal(2, results.Count);
            Assert.All(results, r => Assert.Equal("PASSED", r.RequirementOutcome));
            var evidence = await Db(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == state.Id && e.IsCurrent).ToListAsync());
            var pan = results.Single(r => r.RequirementKey == "PAN_ID");
            var aadhaar = results.Single(r => r.RequirementKey == "AADHAAR_ID");
            Assert.Equal("PAN", pan.DocumentType);
            Assert.Equal("AADHAAR", aadhaar.DocumentType);
            Assert.Equal(evidence.Single(e => e.RequirementKey == "PAN_ID" && e.SideKey == "FRONT").Id, pan.FrontEvidenceId);
            Assert.Equal(evidence.Single(e => e.RequirementKey == "AADHAAR_ID" && e.SideKey == "FRONT").Id, aadhaar.FrontEvidenceId);
            Assert.Equal(evidence.Single(e => e.RequirementKey == "AADHAAR_ID" && e.SideKey == "BACK").Id, aadhaar.BackEvidenceId);

            var overview = await Overview(client, state.Id);
            Assert.Equal("VALIDATED", Item(overview, "PAN_ID").ProcessingStatus);
            Assert.Equal("VALIDATED", Item(overview, "AADHAAR_ID").ProcessingStatus);

            // The applicant never receives raw text or an unmasked identifier.
            var json = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/requirements")).Content.ReadAsStringAsync()
                + JsonSerializer.Serialize(done, ApiHelpers.Json);
            Assert.DoesNotContain("ABCPD1234E", json);
            Assert.DoesNotContain("234567890124", json);
            Assert.DoesNotContain("SAMPLE PERSON", json);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_document_of_another_type_never_satisfies_the_requirement()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1, max: 3));
        try
        {
            var (state, client) = await StartedAsync();
            Fake.AnalyzeActualByHint["PAN"] = "AADHAAR";                                  // the applicant shows an Aadhaar for the PAN requirement
            var r = await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            var item = Item(r.Requirements, "PAN_ID");
            Assert.Equal("RECAPTURE_REQUIRED", item.ProcessingStatus);
            Assert.Contains("DOCUMENT_TYPE_MISMATCH", item.ProcessingReasons!);
            Assert.Equal(RequirementSideStatus.NEEDS_RECAPTURE, item.Sides.Single().Status);
            Assert.True(item.Sides.Single().CanCapture);                                  // attempts remain
            var stored = (await Results(state.Id)).Single();
            Assert.Equal("RECAPTURE", stored.RequirementOutcome);                         // recorded as a mismatch, not as PAN
            Assert.Equal("PAN", Fake.AnalyzeRequests.Single().DocumentTypeHint);          // the expected type was the snapshot's, not what OCR saw

            Fake.AnalyzeActualByHint.Clear();
            var again = await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 1));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, again.Session.CurrentStation);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Only_the_failing_requirement_returns_to_recapture_and_the_other_is_not_analysed_again()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2));
        try
        {
            var (state, client) = await StartedAsync();
            Fake.AnalyzeActualByHint["AADHAAR"] = null;                                   // unsupported layout for the Aadhaar only
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            var r = await Ok(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 0));

            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            Assert.Equal("VALIDATED", Item(r.Requirements, "PAN_ID").ProcessingStatus);   // untouched
            Assert.Equal("COMPLETE", Item(r.Requirements, "PAN_ID").State);
            Assert.Equal("RECAPTURE_REQUIRED", Item(r.Requirements, "AADHAAR_ID").ProcessingStatus);
            Assert.Equal(2, Fake.AnalyzeCalls);

            Fake.AnalyzeActualByHint.Clear();
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 1));
            var done = await Ok(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 1));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, done.Session.CurrentStation);
            Assert.Equal(3, Fake.AnalyzeCalls);                                           // PAN was reused, not re-run

            var results = await Results(state.Id);
            Assert.Single(results, x => x.RequirementKey == "PAN_ID");                    // no duplicate persistence
            Assert.Equal(2, results.Count(x => x.RequirementKey == "AADHAAR_ID"));
            Assert.Single(results, x => x.RequirementKey == "AADHAAR_ID" && x.IsCurrent); // the older result is superseded, not current
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_stale_analysis_never_overwrites_a_newer_capture()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1, max: 3));
        try
        {
            var (state, client) = await StartedAsync();
            Fake.AnalyzeActionByHint["PAN"] = "RETRY";
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Fake.AnalyzeActionByHint.Clear();
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 1));
            var results = await Results(state.Id);
            Assert.Equal(2, results.Count);
            Assert.Equal("RECAPTURE", results[0].RequirementOutcome);
            Assert.False(results[0].IsCurrent);
            Assert.True(results[1].IsCurrent);
            Assert.Equal("PASSED", results[1].RequirementOutcome);
            Assert.Equal("VALIDATED", Item(await Overview(client, state.Id), "PAN_ID").ProcessingStatus); // derived from the newest evidence only
        }
        finally { await ResetAsync(admin); }
    }

    // retry and idempotency

    [Fact]
    public async Task Retry_after_a_processing_outage_is_idempotent_and_never_duplicates_results()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2));
        try
        {
            var (state, client) = await StartedAsync();
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            Fake.Outcome = "UNAVAILABLE";
            var r = await Ok(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 0));
            Fake.Outcome = "SUCCESS";
            Assert.True(r.Session.ProcessingPending);                                     // an outage is never reported as a pass
            Assert.Equal(StationKey.DOCUMENT_VERIFICATION, r.Session.CurrentStation);
            Assert.NotEqual("VALIDATED", Item(r.Requirements, "PAN_ID").ProcessingStatus);
            Assert.Empty(await Results(state.Id));

            var retried = await (await client.PostAsync($"/api/kyc/sessions/{state.Id}/process", null)).ReadAsync<SessionStateDto>();
            Assert.False(retried.ProcessingPending);
            Assert.Equal(2, (await Results(state.Id)).Count);

            var duplicate = await client.PostAsync($"/api/kyc/sessions/{state.Id}/process", null);   // a duplicate request
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.Equal(2, (await Results(state.Id)).Count);
        }
        finally { await ResetAsync(admin); }
    }

    // skip and alternatives

    [Fact]
    public async Task A_skipped_optional_requirement_is_never_processed_or_shown_as_validated()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false, sides: ["FRONT"]));
        try
        {
            var (state, client) = await StartedAsync();
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            var r = await Ok(await client.PostAsync($"/api/kyc/sessions/{state.Id}/requirements/VOTER_ID/skip", null));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            Assert.Equal(["PAN"], Fake.AnalyzeRequests.Select(x => x.DocumentTypeHint!).ToArray());
            Assert.Equal("SKIPPED", Item(r.Requirements, "VOTER_ID").ProcessingStatus);
            Assert.Equal("VALIDATED", Item(r.Requirements, "PAN_ID").ProcessingStatus);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Only_the_completed_alternative_is_processed()
    {
        var admin = await UseAsync(R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, "PROOF"), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, "PROOF"), R("PAN_ID", RequiredDocumentType.PAN, 3));
        try
        {
            var (state, client) = await StartedAsync();
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));             // started, then abandoned
            await Ok(await Cap(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
            await Ok(await Cap(client, state.Id, "PASSPORT_ID", "ADDRESS_PAGE", 0));
            var r = await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            Assert.Equal(["PAN", "PASSPORT"], Fake.AnalyzeRequests.Select(x => x.DocumentTypeHint!).Order().ToArray());
            Assert.Equal("NOT_NEEDED", Item(r.Requirements, "AADHAAR_ID").ProcessingStatus);
            Assert.DoesNotContain(await Results(state.Id), x => x.RequirementKey == "AADHAAR_ID");
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task An_unsuccessful_alternative_does_not_block_the_other()
    {
        var admin = await UseAsync(R("VOTER_ID", RequiredDocumentType.VOTER_ID, 1, "PROOF", max: 1, sides: ["FRONT"]), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, "PROOF"));
        try
        {
            var (state, client) = await StartedAsync();
            Fake.AnalyzeActionByHint["VOTER_ID"] = "RETRY";
            var r = await Ok(await Cap(client, state.Id, "VOTER_ID", "FRONT", 0));
            Fake.AnalyzeActionByHint.Clear();
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);          // the Aadhaar used its only attempt...
            Assert.Equal("FAILED", Item(r.Requirements, "VOTER_ID").State);
            await Ok(await Cap(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));             // ...and the passport still works
            var done = await Ok(await Cap(client, state.Id, "PASSPORT_ID", "ADDRESS_PAGE", 0));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, done.Session.CurrentStation);
        }
        finally { await ResetAsync(admin); }
    }

    // manual review and expiry

    private async Task<(SessionStateDto State, HttpClient Client)> ThroughSelfieAsync(params (string Req, string Side)[] captures)
    {
        var (state, client) = await StartedAsync();
        foreach (var (req, side) in captures) await Ok(await Cap(client, state.Id, req, side, 0));
        var s = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
        if (s.ExpectedCapture == EvidenceType.SELFIE)
            s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        return (s, client);
    }

    [Fact]
    public async Task A_requirement_needing_review_reaches_the_existing_queue_with_its_key_and_reviewer_recapture_supersedes_its_analyses()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 2));
        try
        {
            Fake.AnalyzeActionByHint["PAN"] = "MANUAL_REVIEW";
            var (s, client) = await ThroughSelfieAsync(("PAN_ID", "FRONT"), ("AADHAAR_ID", "FRONT"), ("AADHAAR_ID", "BACK"));
            Assert.True(s.ManualReviewRequired);
            var results = await Results(s.Id);
            Assert.Equal("REVIEW", results.Single(r => r.RequirementKey == "PAN_ID").RequirementOutcome);
            Assert.Equal("PASSED", results.Single(r => r.RequirementKey == "AADHAAR_ID").RequirementOutcome);
            Assert.Equal("MANUAL_REVIEW", Item(await Overview(client, s.Id), "PAN_ID").ProcessingStatus);

            var queue = await (await admin.GetAsync("/api/reviews/queue")).Content.ReadAsStringAsync();
            Assert.Contains(s.Id.ToString(), queue);
            Assert.Contains("PAN_ID", queue);                                             // the reviewer can see which requirement
            Assert.DoesNotContain("ABCPD1234E", queue);

            var info = await admin.PostAsJsonAsync($"/api/reviews/{s.Id}/actions", new
            {
                action = "REQUEST_INFO", comment = "The PAN needs a clearer photo", recaptureTarget = "DOCUMENT", applicantMessage = "Please retake your documents.",
            });
            Assert.True(info.IsSuccessStatusCode, await info.Content.ReadAsStringAsync());
            Assert.DoesNotContain(await Results(s.Id), r => r.IsCurrent);                  // old analyses no longer count
            Assert.Equal(0, await Db(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == s.Id && e.RequirementKey == null && e.EvidenceType != EvidenceType.SELFIE)));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_confirmed_expired_licence_requirement_fails_with_an_expiry_reason_not_an_ocr_reason()
    {
        var admin = await UseAsync(R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 1, max: 3));
        try
        {
            var (state, client) = await StartedAsync();
            Fake.AnalyzeDlValidTill = "2020-01-01";
            await Ok(await Cap(client, state.Id, "DL_ID", "FRONT", 0));
            var r = await Ok(await Cap(client, state.Id, "DL_ID", "BACK", 0));
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            var item = Item(r.Requirements, "DL_ID");
            Assert.Equal("RECAPTURE_REQUIRED", item.ProcessingStatus);
            Assert.Contains("DOCUMENT_EXPIRED", item.ProcessingReasons!);
            var stored = (await Results(state.Id)).Single();
            Assert.Equal("EXPIRED", stored.ExpiryStatus);
            Assert.Equal("FAILED", stored.RequirementOutcome);                            // a confirmed failure, distinct from an unresolved result
            Assert.Contains("expired", r.Session.StatusMessage ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task An_unresolved_licence_expiry_cannot_pass_automatically_and_cannot_be_approved_without_a_reviewer_date()
    {
        var admin = await UseAsync(R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 1));
        try
        {
            Fake.AnalyzeExpiryOverride = "UNRESOLVED:EXPIRY_UNCERTAIN";
            var (s, client) = await ThroughSelfieAsync(("DL_ID", "FRONT"), ("DL_ID", "BACK"));
            var stored = (await Results(s.Id)).Single();
            Assert.NotEqual("PASSED", stored.RequirementOutcome);
            Assert.Equal("REVIEW", stored.RequirementOutcome);
            Assert.True(s.ManualReviewRequired);
            var approve = await admin.PostAsJsonAsync($"/api/reviews/{s.Id}/actions", new { action = "APPROVE", comment = "Checked the licence image against the extracted data" });
            Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);                    // the existing approval guard now covers requirement results
            using var doc = JsonDocument.Parse(await approve.Content.ReadAsStringAsync());
            Assert.Equal("EXPIRY_RESOLUTION_REQUIRED", doc.RootElement.GetProperty("code").GetString());
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task The_workflow_policy_ALWAYS_MANUAL_REVIEW_routes_a_clean_document_to_review()
    {
        Fake.ResetAnalyze();
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1) with { ValidationPolicy = "ALWAYS_MANUAL_REVIEW" });
        try
        {
            var (state, client) = await StartedAsync();
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            var stored = (await Results(state.Id)).Single();
            Assert.Equal("REVIEW", stored.RequirementOutcome);
            Assert.Contains("POLICY_ALWAYS_MANUAL_REVIEW", stored.OutcomeReasonsJson!);
        }
        finally { await ResetAsync(admin); }
    }
}
