using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Kyc.API.Data;
using Kyc.API.Data.Seed;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>The approved workflow decisions on the default (single-document) journey: PAN front only, time limit, ask a person, queue age.</summary>
public class WorkflowDecisionTests : IClassFixture<KycApiFactory>, IAsyncLifetime
{
    // Legacy compatibility set: this class's subject is the single-document station path (decision D6 keeps it for stored cases).
    public Task InitializeAsync() => factory.UseLegacyWorkflowAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private readonly KycApiFactory factory;

    public WorkflowDecisionTests(KycApiFactory factory)
    {
        this.factory = factory;
        factory.Processing.Outcome = null!;
        factory.Processing.CaptureIssues = [];
        factory.Processing.CaptureDetectedType = null;
        factory.Processing.AnalyzeDocumentType = "PAN";
        factory.Processing.AnalyzeAction = "PROCEED";
    }

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private async Task<(SessionStateDto State, HttpClient Client)> StartedAsync()
    {
        var (state, client) = await factory.NewSessionAsync();
        var started = await (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).ReadAsync<SessionStateDto>();
        return (started, client);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient c, Guid id, EvidenceType type, string? method = null)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(ApiHelpers.Jpeg()), "file", "x.jpg" }, { new StringContent(type.ToString()), "captureType" } };
        if (method is not null) form.Add(new StringContent(method), "captureMethod");
        return c.PostAsync($"/api/kyc/sessions/{id}/capture", form);
    }

    private async Task<SessionStateDto> OkAsync(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return await r.ReadAsync<SessionStateDto>();
    }

    /// <summary>Makes the current capture station's time look used up, with the given retries already spent.</summary>
    private Task<int> ElapseAsync(Guid id, int retriesUsed) => WithDb(async db =>
    {
        var session = await db.KycSessions.SingleAsync(s => s.Id == id);
        var progress = JsonNode.Parse(session.StationProgressJson)!.AsArray();
        var station = progress.Single(p => p!["key"]!.ToString() is "DOCUMENT_CAPTURE" or "1")!;
        station["startedAt"] = DateTimeOffset.UtcNow.AddSeconds(-601);
        station["retriesUsed"] = retriesUsed;
        session.StationProgressJson = progress.ToJsonString();
        return await db.SaveChangesAsync();
    });

    [Fact]
    public async Task A_new_session_has_a_600_second_document_capture_limit()
    {
        var (state, _) = await StartedAsync();
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, state.CurrentStation);
        Assert.InRange((state.StationDeadline!.Value - DateTimeOffset.UtcNow).TotalSeconds, 560, 601);
    }

    [Fact]
    public async Task After_the_last_time_limit_only_asking_a_person_is_accepted_and_it_ends_in_review()
    {
        var (state, client) = await StartedAsync();
        await ElapseAsync(state.Id, retriesUsed: 2);

        var late = await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT);
        Assert.Contains("STATION_TIMED_OUT", await late.Content.ReadAsStringAsync());
        var now = await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>();
        Assert.Equal((SessionStatus.IN_PROGRESS, true, (DateTimeOffset?)null), (now.Status, now.CaptureTimedOut, now.StationDeadline));
        foreach (var method in new[] { null, "MANUAL_FALLBACK" })
            Assert.Contains("STATION_TIMED_OUT", await (await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT, method)).Content.ReadAsStringAsync());

        await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT, "ASSISTED_REVIEW"));
        var done = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_BACK, "ASSISTED_REVIEW"));
        Assert.Equal(StationKey.SELFIE_CAPTURE, done.CurrentStation);
        Assert.True(done.ManualReviewRequired);
        Assert.False(done.CaptureTimedOut);
        Assert.Equal(0, await WithDb(db => db.DocumentOcrResults.CountAsync(x => x.KycSessionId == state.Id)));
    }

    [Fact]
    public async Task The_assisted_request_that_itself_finds_the_time_gone_is_accepted()
    {
        var (state, client) = await StartedAsync();
        await ElapseAsync(state.Id, retriesUsed: 2);
        var r = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT, "ASSISTED_REVIEW"));
        Assert.True(r.ManualReviewRequired);
    }

    [Fact]
    public async Task A_selfie_cannot_use_the_document_assisted_route()
    {
        var (state, client) = await StartedAsync();
        await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_BACK));
        var r = await SendAsync(client, state.Id, EvidenceType.SELFIE, "ASSISTED_REVIEW");
        Assert.Contains("ASSISTED_NOT_AVAILABLE", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_recognised_PAN_front_needs_no_back_and_a_back_sent_anyway_is_refused_not_dropped()
    {
        var (state, client) = await StartedAsync();
        factory.Processing.CaptureDetectedType = "PAN";
        var r = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        Assert.Equal(StationKey.SELFIE_CAPTURE, r.CurrentStation);
        Assert.Contains("CAPTURE_OUT_OF_ORDER", await (await SendAsync(client, state.Id, EvidenceType.DOCUMENT_BACK)).Content.ReadAsStringAsync());
        Assert.Equal(1, await WithDb(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == state.Id && e.EventType == KycEventType.DOCUMENT_BACK_NOT_REQUIRED)));
    }

    [Theory]
    [InlineData("AADHAAR")]
    [InlineData(null)]
    public async Task Any_other_or_unrecognised_front_still_needs_its_back(string? detected)
    {
        var (state, client) = await StartedAsync();
        factory.Processing.CaptureDetectedType = detected;
        var r = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        Assert.Equal(EvidenceType.DOCUMENT_BACK, r.ExpectedCapture);
    }

    [Fact]
    public async Task A_session_that_started_before_the_rule_keeps_asking_for_the_PAN_back()
    {
        var (state, client) = await StartedAsync();
        await WithDb(async db =>
        {
            var session = await db.KycSessions.SingleAsync(s => s.Id == state.Id);
            session.ConfigurationSnapshotJson = session.ConfigurationSnapshotJson.Replace("\"panFrontOnly\":true", "\"panFrontOnly\":false");
            return await db.SaveChangesAsync();
        });
        factory.Processing.CaptureDetectedType = "PAN";
        var r = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        Assert.Equal(EvidenceType.DOCUMENT_BACK, r.ExpectedCapture);
    }

    [Fact]
    public async Task A_waived_back_on_a_document_that_reads_as_something_else_goes_to_a_person()
    {
        var (state, client) = await StartedAsync();
        factory.Processing.CaptureDetectedType = "PAN";
        factory.Processing.AnalyzeDocumentType = "AADHAAR";
        var r = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        Assert.True(r.ManualReviewRequired);
    }

    [Fact]
    public async Task Configured_to_fail_a_document_out_of_retries_still_goes_to_a_person()
    {
        var (state, client) = await StartedAsync();
        await WithDb(async db =>
        {
            var session = await db.KycSessions.SingleAsync(s => s.Id == state.Id);
            var snapshot = JsonNode.Parse(session.ConfigurationSnapshotJson)!;
            var station = snapshot["stations"]!.AsArray()[2]!;
            station["maxRetries"] = 0;
            station["failureAction"] = "FAIL_SESSION";
            session.ConfigurationSnapshotJson = snapshot.ToJsonString();
            return await db.SaveChangesAsync();
        });
        factory.Processing.AnalyzeAction = "RETRY";
        await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        var r = await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_BACK));
        Assert.Equal((SessionStatus.IN_PROGRESS, true, StationKey.SELFIE_CAPTURE), (r.Status, r.ManualReviewRequired, r.CurrentStation));
        Assert.Equal(1, await WithDb(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == state.Id && e.EventType == KycEventType.DOCUMENT_UNVERIFIED)));
    }

    // queue ageing

    [Theory]
    [InlineData(100.0, null, null, "NOT_CONFIGURED")]
    [InlineData(1.0, 2.0, 8.0, "ON_TIME")]
    [InlineData(2.0, 2.0, 8.0, "WARNING")]
    [InlineData(8.0, 2.0, 8.0, "ESCALATED")]
    [InlineData(9.0, null, 8.0, "ESCALATED")]
    [InlineData(100.0, 0.0, -1.0, "NOT_CONFIGURED")]
    public void Age_state_uses_only_the_thresholds_that_are_set(double waiting, double? warn, double? escalate, string expected) =>
        Assert.Equal(expected, ReviewService.AgeState(TimeSpan.FromHours(waiting), new ReviewOptions { AgeWarningHours = warn, EscalationHours = escalate }));

    [Fact]
    public async Task The_queue_shows_how_long_a_case_has_waited_and_age_changes_nothing()
    {
        var (state, client) = await StartedAsync();
        factory.Processing.AnalyzeAction = "MANUAL_REVIEW";
        await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_FRONT));
        await OkAsync(await SendAsync(client, state.Id, EvidenceType.DOCUMENT_BACK));
        await OkAsync(await SendAsync(client, state.Id, EvidenceType.SELFIE));
        await WithDb(db => db.KycSessions.Where(s => s.Id == state.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.CompletedAt, DateTimeOffset.UtcNow.AddDays(-90))));
        var staff = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        (await staff.PostAsJsonAsync($"/api/reviews/{state.Id}/actions", new { action = "COMMENT", comment = "Looking at it" })).EnsureSuccessStatusCode();

        var queue = await (await staff.GetAsync("/api/reviews/queue?pageSize=100")).ReadAsync<PagedResult<ReviewQueueItemDto>>();
        var item = queue.Items.Single(i => i.SessionId == state.Id);
        Assert.InRange(item.WaitingMinutes, 90 * 24 * 60 - 5, 90 * 24 * 60 + 5); // a note does not restart the wait
        Assert.Equal("NOT_CONFIGURED", item.AgeState);
        var ageing = await (await staff.GetAsync("/api/reviews/ageing")).ReadAsync<ReviewAgeingDto>();
        Assert.Equal(((double?)null, (double?)null, 0, 0), (ageing.WarningHours, ageing.EscalationHours, ageing.Warning, ageing.Escalated));
        Assert.True(ageing.Waiting >= 1);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, (await (await client.GetAsync($"/api/kyc/sessions/{state.Id}")).ReadAsync<SessionStateDto>()).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/reviews/ageing")).StatusCode);
    }

    // the one-time workflow upgrade

    [Fact]
    public async Task An_existing_300_second_default_is_republished_once_at_600_and_a_later_choice_is_respected()
    {
        Task<(int Version, int Timeout)> Active() => WithDb(async db =>
        {
            var v = await db.WorkflowVersions.Include(x => x.Stations).ThenInclude(s => s.Configuration)
                .SingleAsync(x => x.WorkflowDefinition.Code == "STANDARD_KYC" && x.Status == WorkflowVersionStatus.PUBLISHED);
            return (v.VersionNumber, v.Stations.Single(s => s.StationKey == StationKey.DOCUMENT_CAPTURE).Configuration.TimeoutSeconds);
        });
        Task<int> Set300() => WithDb(async db =>
        {
            var v = await db.WorkflowVersions.Include(x => x.Stations).ThenInclude(s => s.Configuration)
                .SingleAsync(x => x.WorkflowDefinition.Code == "STANDARD_KYC" && x.Status == WorkflowVersionStatus.PUBLISHED);
            v.Stations.Single(s => s.StationKey == StationKey.DOCUMENT_CAPTURE).Configuration.TimeoutSeconds = 300;
            return await db.SaveChangesAsync();
        });
        async Task Seed()
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
        }

        var before = await Active();
        await Set300();
        await Seed();
        var upgraded = await Active();
        Assert.Equal((before.Version + 1, 600), upgraded);
        await Seed();
        Assert.Equal(upgraded, await Active());

        await Set300(); // a deliberate later change
        await Seed();
        Assert.Equal((upgraded.Version, 300), await Active());
        await WithDb(db => db.StationConfigurations.Where(c => c.TimeoutSeconds == 300 && c.Title == "Document Capture")
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.TimeoutSeconds, 600)));
    }
}
