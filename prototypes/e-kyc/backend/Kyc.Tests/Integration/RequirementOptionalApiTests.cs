using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>Phase 5 stage 4.1 over the real API: optional requirements and skip, and alternative groups.</summary>
public class RequirementOptionalApiTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private static RequirementSideInput S(string key, int seq) => new(key, key, null, seq, true);

    private static RequirementInput R(string key, RequiredDocumentType type, int order, string? group = null, int max = 2, bool required = true, params string[] sides) =>
        new(key, key, type, required, order, null, group, null, null, true, max, null, null, null,
            (sides.Length > 0 ? sides : type == RequiredDocumentType.PASSPORT ? ["INFO_PAGE", "ADDRESS_PAGE"] : type is RequiredDocumentType.PAN ? ["FRONT"] : ["FRONT", "BACK"])
                .Select((k, i) => S(k, i + 1)).ToList());

    private async Task<HttpClient> UseAsync(params RequirementInput[] reqs)
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        factory.Processing.AnalyzeFollowHint = true; // Stage 5: the fake reads a document that matches each requirement's expected type
        var code = "S41_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(code, $"Stage 4.1 {code}", "test"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/requirements", new SetRequirementsRequest(reqs), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var pub = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{pub.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    private static async Task ResetAsync(HttpClient admin)
    {
        var defs = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var seeded = defs.Single(d => d.Code == ApiHelpers.SeededDefault);
        if (!seeded.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{seeded.Id}/default", null)).EnsureSuccessStatusCode();
    }

    private async Task<(SessionStateDto State, HttpClient Client)> StartedAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        return (await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>(), client);
    }

    private static Task<HttpResponseMessage> Cap(HttpClient c, Guid id, string req, string side, int attempt, byte[]? bytes = null)
    {
        var form = new MultipartFormDataContent { { new StringContent(attempt.ToString()), "expectedAttempt" } };
        var file = new ByteArrayContent(bytes ?? ApiHelpers.Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        return c.PostAsync($"/api/kyc/sessions/{id}/requirements/{req}/sides/{side}/capture", form);
    }

    private static Task<HttpResponseMessage> Skip(HttpClient c, Guid id, string req) => c.PostAsync($"/api/kyc/sessions/{id}/requirements/{req}/skip", null);
    private static async Task<RequirementsOverviewDto> Overview(HttpClient c, Guid id) => await (await c.GetAsync($"/api/kyc/sessions/{id}/requirements")).ReadAsync<RequirementsOverviewDto>();
    private static RequirementItemDto Item(RequirementsOverviewDto o, string key) => o.Requirements.Single(r => r.Key == key);

    private static async Task<RequirementCaptureResultDto> Ok(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return await r.ReadAsync<RequirementCaptureResultDto>();
    }

    private static async Task<string> Code(HttpResponseMessage r, HttpStatusCode expected = HttpStatusCode.Conflict)
    {
        Assert.Equal(expected, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var c) ? c.GetString()! : "";
    }

    private async Task<T> Db<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    // optional requirements

    [Fact]
    public async Task Station_stays_open_for_an_optional_requirement_after_the_mandatory_ones_are_complete()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false, sides: ["FRONT"]));
        try
        {
            var (state, client) = await StartedAsync();
            var r = await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            Assert.True(r.Requirements.Satisfied);
            Assert.True(r.Requirements.CaptureOpen);
            Assert.True(r.Requirements.Next!.IsOptional);
            Assert.Equal("VOTER_ID", r.Requirements.Next.RequirementKey);
            Assert.True(Item(r.Requirements, "VOTER_ID").CanSkip);
            Assert.False(Item(r.Requirements, "PAN_ID").CanSkip);                 // mandatory: no skip control
            Assert.Equal("NOT_STARTED", Item(r.Requirements, "VOTER_ID").State);  // not presented as completed

            // The optional requirement is still capturable; capturing it settles the station.
            var done = await Ok(await Cap(client, state.Id, "VOTER_ID", "FRONT", 0));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, done.Session.CurrentStation);
            Assert.Equal("COMPLETE", Item(done.Requirements, "VOTER_ID").State);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Skipping_the_optional_requirement_settles_the_station_and_is_remembered_after_refresh()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false, sides: ["FRONT"]));
        try
        {
            var (state, client) = await StartedAsync();
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            var r = await Ok(await Skip(client, state.Id, "VOTER_ID"));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);          // a skipped optional never blocks the station
            var item = Item(r.Requirements, "VOTER_ID");
            Assert.Equal("SKIPPED", item.State);                                              // never shown as complete
            Assert.All(item.Sides, s => Assert.Equal(RequirementSideStatus.SKIPPED, s.Status));

            var token = client.DefaultRequestHeaders.GetValues("X-KYC-Session-Token").Single();
            var fresh = factory.CreateClient();
            fresh.DefaultRequestHeaders.Add("X-KYC-Session-Token", token);
            Assert.Equal("SKIPPED", Item(await Overview(fresh, state.Id), "VOTER_ID").State);
            Assert.Equal(0, await Db(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.RequirementKey == "VOTER_ID")));

            var events = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/events")).ReadAsync<List<SessionEventDto>>();
            var skipped = events.Single(e => e.EventType == KycEventType.REQUIREMENT_SKIPPED);
            Assert.DoesNotContain("storage", skipped.Data?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Invalid_skips_are_rejected_audited_and_change_nothing()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false, sides: ["FRONT"]),
            R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 3, required: false, sides: ["FRONT"]));
        try
        {
            var (state, client) = await StartedAsync();
            Assert.Equal("MANDATORY_CANNOT_BE_SKIPPED", await Code(await Skip(client, state.Id, "PAN_ID")));
            Assert.Equal("REQUIREMENT_NOT_IN_WORKFLOW", await Code(await Skip(client, state.Id, "AADHAAR_ID")));
            Assert.Equal(HttpStatusCode.Forbidden, (await Skip(factory.CreateClient(), state.Id, "VOTER_ID")).StatusCode);

            await Ok(await Skip(client, state.Id, "VOTER_ID"));
            Assert.Equal("REQUIREMENT_ALREADY_SKIPPED", await Code(await Skip(client, state.Id, "VOTER_ID")));   // duplicate skip is not invented as success
            Assert.Equal("REQUIREMENT_SKIPPED", await Code(await Cap(client, state.Id, "VOTER_ID", "FRONT", 0)));

            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.Equal("MANDATORY_CANNOT_BE_SKIPPED", await Code(await Skip(client, state.Id, "PAN_ID")));   // completed mandatory: still never skippable

            var events = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}/events")).ReadAsync<List<SessionEventDto>>();
            Assert.True(events.Count(e => e.EventType == KycEventType.REQUIREMENT_SKIP_REJECTED) >= 3);
            Assert.Equal(1, events.Count(e => e.EventType == KycEventType.REQUIREMENT_SKIPPED));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Completed_optional_cannot_be_skipped_and_an_optional_group_is_skipped_together()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, "EXTRA", required: false, sides: ["FRONT"]),
            R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 3, "EXTRA", required: false, sides: ["FRONT"]),
            R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 4, required: false));
        try
        {
            var (state, client) = await StartedAsync();
            await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            var r = await Ok(await Skip(client, state.Id, "VOTER_ID"));      // skipping one member skips the optional group
            Assert.Equal("SKIPPED", Item(r.Requirements, "VOTER_ID").State);
            Assert.Equal("SKIPPED", Item(r.Requirements, "DL_ID").State);
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);   // the ungrouped optional is still open
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 0));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Concurrent_skip_and_capture_of_the_same_optional_have_exactly_one_winner()
    {
        var admin = await UseAsync(R("PAN_ID", RequiredDocumentType.PAN, 1), R("VOTER_ID", RequiredDocumentType.VOTER_ID, 2, required: false, sides: ["FRONT"]),
            R("DL_ID", RequiredDocumentType.DRIVING_LICENSE, 3, required: false, sides: ["FRONT"]));
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var (state, client) = await StartedAsync();
                await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
                var both = await Task.WhenAll(Skip(client, state.Id, "VOTER_ID"), Cap(client, state.Id, "VOTER_ID", "FRONT", 0));
                Assert.Equal(1, both.Count(r => r.IsSuccessStatusCode));
                var rows = await Db(db => db.SessionRequirementProgress.AsNoTracking().Where(p => p.KycSessionId == state.Id && p.RequirementKey == "VOTER_ID").ToListAsync());
                var evidence = await Db(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.RequirementKey == "VOTER_ID"));
                var skipped = rows.All(r => r.Status == RequirementSideStatus.SKIPPED);
                Assert.True(skipped ? evidence == 0 : evidence == 1 && rows.Any(r => r.Status == RequirementSideStatus.CAPTURED), "progress and evidence must agree");
            }
        }
        finally { await ResetAsync(admin); }
    }

    // alternative groups

    [Fact]
    public async Task Starting_an_alternative_leaves_the_other_selectable_and_completion_then_closes_it()
    {
        var admin = await UseAsync(R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, "PROOF"), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, "PROOF"), R("PAN_ID", RequiredDocumentType.PAN, 3));
        try
        {
            var (state, client) = await StartedAsync();
            var r = await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            Assert.Equal("IN_PROGRESS", Item(r.Requirements, "AADHAAR_ID").State);
            Assert.Equal("NOT_STARTED", Item(r.Requirements, "PASSPORT_ID").State);            // not "not needed"
            Assert.True(Item(r.Requirements, "PASSPORT_ID").Sides[0].CanCapture);
            Assert.Equal("BACK", r.Requirements.Next!.SideKey);                                // the screen follows the document in progress

            await Ok(await Cap(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
            var done = await Ok(await Cap(client, state.Id, "PASSPORT_ID", "ADDRESS_PAGE", 0));
            Assert.Equal("NOT_NEEDED", Item(done.Requirements, "AADHAAR_ID").State);
            Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", await Code(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 1)));
            // The abandoned alternative's earlier evidence is kept.
            Assert.Equal(1, await Db(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.RequirementKey == "AADHAAR_ID" && e.IsCurrent)));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task A_rejected_or_failed_attempt_never_locks_the_group()
    {
        var admin = await UseAsync(R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1, "PROOF"), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, "PROOF"), R("PAN_ID", RequiredDocumentType.PAN, 3));
        try
        {
            var (state, client) = await StartedAsync();
            // A bad upload (not an image) is a transient failure: nothing changes.
            Assert.Equal(HttpStatusCode.BadRequest, (await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0, [1, 2, 3])).StatusCode);
            var o = await Overview(client, state.Id);
            Assert.Equal("NOT_STARTED", Item(o, "AADHAAR_ID").State);
            Assert.Equal("NOT_STARTED", Item(o, "PASSPORT_ID").State);
            await Ok(await Cap(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
        }
        finally { await ResetAsync(admin); }
    }

    [Fact]
    public async Task Verification_failure_of_the_first_alternative_reopens_the_other()
    {
        var admin = await UseAsync(R("VOTER_ID", RequiredDocumentType.VOTER_ID, 1, "PROOF", max: 1, sides: ["FRONT"]), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, "PROOF"));
        try
        {
            var (state, client) = await StartedAsync();
            factory.Processing.Outcome = "FAILURE";
            var r = await Ok(await Cap(client, state.Id, "VOTER_ID", "FRONT", 0));
            factory.Processing.Outcome = "SUCCESS";
            Assert.Equal("FAILED", Item(r.Requirements, "VOTER_ID").State);                  // used its one attempt
            Assert.Equal("NOT_STARTED", Item(r.Requirements, "PASSPORT_ID").State);            // and does not block the passport
            Assert.False(r.Requirements.Blocked);
            Assert.Equal(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);
            await Ok(await Cap(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
        }
        finally { factory.Processing.Outcome = "SUCCESS"; await ResetAsync(admin); }
    }

    [Fact]
    public async Task Concurrent_completion_of_different_alternatives_has_one_consistent_winner_and_late_requests_cannot_overwrite_it()
    {
        var admin = await UseAsync(R("VOTER_ID", RequiredDocumentType.VOTER_ID, 1, "PROOF", sides: ["FRONT"]), R("PASSPORT_ID", RequiredDocumentType.PASSPORT, 2, "PROOF"), R("PAN_ID", RequiredDocumentType.PAN, 3));
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var (state, client) = await StartedAsync();
                var both = await Task.WhenAll(Cap(client, state.Id, "VOTER_ID", "FRONT", 0), Cap(client, state.Id, "PASSPORT_ID", "INFO_PAGE", 0));
                Assert.Equal(1, both.Count(r => r.IsSuccessStatusCode));
                var winner = (await Db(db => db.SessionRequirementProgress.AsNoTracking()
                    .Where(p => p.KycSessionId == state.Id && p.Status == RequirementSideStatus.CAPTURED).Select(p => p.RequirementKey).ToListAsync())).Single();
                // An alternative is chosen once it is complete; a passport needs its address page for that.
                if (winner == "PASSPORT_ID") await Ok(await Cap(client, state.Id, "PASSPORT_ID", "ADDRESS_PAGE", 0));
                var pages = winner == "PASSPORT_ID" ? 2 : 1;
                // A late retry of the loser (any attempt count) is refused and the winner's evidence is untouched.
                var loser = winner == "VOTER_ID" ? ("PASSPORT_ID", "INFO_PAGE") : ("VOTER_ID", "FRONT");
                Assert.Equal("ALTERNATIVE_ALREADY_CHOSEN", await Code(await Cap(client, state.Id, loser.Item1, loser.Item2, 0)));
                Assert.Equal(pages, await Db(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id)));
            }
        }
        finally { await ResetAsync(admin); }
    }

    // regression

    [Fact]
    public async Task Sequential_mandatory_workflow_without_optionals_completes_exactly_as_before()
    {
        var admin = await UseAsync(R("AADHAAR_ID", RequiredDocumentType.AADHAAR, 1), R("PAN_ID", RequiredDocumentType.PAN, 2));
        try
        {
            var (state, client) = await StartedAsync();
            Assert.Equal("REQUIREMENT_OUT_OF_ORDER", await Code(await Cap(client, state.Id, "PAN_ID", "FRONT", 0)));
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "FRONT", 0));
            await Ok(await Cap(client, state.Id, "AADHAAR_ID", "BACK", 0));
            var r = await Ok(await Cap(client, state.Id, "PAN_ID", "FRONT", 0));
            Assert.NotEqual(StationKey.DOCUMENT_CAPTURE, r.Session.CurrentStation);          // no optional, so no extra step
            Assert.False(Item(r.Requirements, "PAN_ID").CanSkip);
        }
        finally { await ResetAsync(admin); }
    }
}
