using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Liveness;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

public sealed class LivenessFactory : KycApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(TestPad.Approve);
    }

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Liveness:Enabled"] = "true",
        ["Liveness:AssessmentTimeoutSeconds"] = "2",
        ["Liveness:MaxAttempts"] = "3",
        ["Biometrics:AllowMockFaceMatch"] = "false", // the shipped default
    };
}

/// <summary>
/// Phase 3 API behaviour with a fake measurement service. These tests prove workflow, policy, idempotency and failure handling.
/// They do NOT prove that liveness detection works on real faces or against real attacks.
/// </summary>
public class LivenessTests(LivenessFactory factory) : IClassFixture<LivenessFactory>
{
    private static string Url(Guid id, string tail) => $"/api/kyc/sessions/{id}/liveness/{tail}";

    private async Task<(SessionStateDto State, HttpClient Client)> AtSelfieAsync()
    {
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.ResetLiveness();
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        var s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
        Assert.Equal(StationKey.SELFIE_CAPTURE, s.CurrentStation);
        return (s, client);
    }

    private static async Task<LivenessChallengeDto> IssueAsync(HttpClient c, Guid id)
    {
        var r = await c.PostAsync(Url(id, "challenge"), null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.ReadAsync<LivenessChallengeDto>();
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient c, Guid id, Guid challenge, int frames = 6, Action<MultipartFormDataContent>? extra = null,
        byte[]? bytes = null)
    {
        var form = new MultipartFormDataContent();
        for (var i = 0; i < frames; i++)
        {
            var f = new ByteArrayContent(bytes ?? ApiHelpers.Jpeg(3000 + i));
            f.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(f, "frames", $"f{i}.jpg");
        }
        extra?.Invoke(form);
        return c.PostAsync(Url(id, $"challenge/{challenge}/frames"), form);
    }

    private static async Task<string> CodeAsync(HttpResponseMessage r) => await r.Content.ReadAsStringAsync();

    // disabled by default

    [Fact]
    public async Task Plain_selfie_upload_is_refused_while_liveness_is_enabled()
    {
        var (s, client) = await AtSelfieAsync();
        var r = await client.CaptureAsync(s.Id, EvidenceType.SELFIE);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("LIVENESS_REQUIRED", await CodeAsync(r));
    }

    // outcomes

    [Fact]
    public async Task Without_a_pad_model_a_perfect_challenge_is_inconclusive_and_goes_to_manual_review()
    {
        var (s, client) = await AtSelfieAsync();
        var ch = await IssueAsync(client, s.Id);
        Assert.InRange(ch.Steps.Count, 2, 3);
        Assert.NotEqual("CENTRE", ch.Steps[0].Step);

        var r = await SubmitAsync(client, s.Id, ch.ChallengeId);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var res = await r.ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("INCONCLUSIVE", res.Liveness.Outcome);
        Assert.Contains("PAD_UNAVAILABLE", res.Liveness.ReasonCodes);
        Assert.True(res.Liveness.ChallengeCompleted);
        Assert.False(res.Liveness.IdentityMatched);
        Assert.NotEqual(SessionStatus.COMPLETED, res.Session.Status);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, res.Session.Status);
    }

    [Fact]
    public async Task With_a_pad_model_a_good_attempt_is_live_confirmed_and_reported_as_not_an_identity_match()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        var ch = await IssueAsync(client, s.Id);
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("LIVE_CONFIRMED", res.Liveness.Outcome);
        Assert.False(res.Liveness.IdentityMatched);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, res.Session.Status); // a PAD model nobody approved decides nothing

        var result = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/result")).ReadAsync<KycResultDto>();
        Assert.Null(result.FaceMatch);                       // no seeded similarity shown as identity verification
        Assert.False(result.Liveness!.IsMock);
        Assert.Equal(CheckStatus.PASSED, result.Liveness.Status);
        Assert.Contains("Identity was not matched", result.Liveness.Summary);
        Assert.Null(result.Liveness.Score);                  // no score is exposed
    }

    [Fact]
    public async Task A_low_pad_score_is_spoof_suspected_even_when_the_challenge_was_completed()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        factory.Processing.PadScore = 0.02;
        var ch = await IssueAsync(client, s.Id);
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("SPOOF_SUSPECTED", res.Liveness.Outcome);
        Assert.True(res.Liveness.ChallengeCompleted);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, res.Session.Status);   // a person looks; nothing is rejected automatically
    }

    [Theory]
    [InlineData("NO_FACE", "NO_FACE")]
    [InlineData("MULTIPLE_FACES", "MULTIPLE_FACES")]
    [InlineData("POOR_LIGHT", "POOR_LIGHT")]
    [InlineData("CHALLENGE_NOT_DONE", "CHALLENGE_NOT_OBSERVED")]
    public async Task Capture_problems_ask_for_a_retry_and_keep_the_applicant_on_the_selfie_station(string mode, string reason)
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.LiveMode = mode;
        var ch = await IssueAsync(client, s.Id);
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("RETRY_REQUIRED", res.Liveness.Outcome);
        Assert.Equal(reason, res.Liveness.ReasonCodes[0]);
        Assert.True(res.Liveness.CanRetry);
        Assert.Equal(StationKey.SELFIE_CAPTURE, res.Session.CurrentStation);
        Assert.Equal(SessionStatus.IN_PROGRESS, res.Session.Status);

        // no frame of a retried attempt is kept
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.Empty(await db.CapturedEvidence.Where(e => e.KycSessionId == s.Id && e.EvidenceType == EvidenceType.SELFIE).ToListAsync());

        // a second attempt gets a different challenge and can succeed
        factory.Processing.LiveMode = "OK";
        var ch2 = await IssueAsync(client, s.Id);
        Assert.NotEqual(ch.ChallengeId, ch2.ChallengeId);
        Assert.Equal(2, ch2.AttemptNumber);
    }

    [Fact]
    public async Task Attempts_are_bounded_and_exhaustion_goes_to_manual_review()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.LiveMode = "NO_FACE";
        LivenessSubmissionResult? last = null;
        for (var i = 1; i <= 3; i++)
        {
            var ch = await IssueAsync(client, s.Id);
            Assert.Equal(i, ch.AttemptNumber);
            last = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        }
        Assert.Equal("INCONCLUSIVE", last!.Liveness.Outcome);
        Assert.Contains("ATTEMPTS_EXHAUSTED", last.Liveness.ReasonCodes);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, last.Session.Status);
        Assert.False(last.Liveness.CanRetry);
        // and no further challenge can be issued
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(Url(s.Id, "challenge"), null)).StatusCode);
    }

    // challenge integrity

    [Fact]
    public async Task Issuing_twice_returns_the_same_open_challenge()
    {
        var (s, client) = await AtSelfieAsync();
        var a = await IssueAsync(client, s.Id);
        var b = await IssueAsync(client, s.Id);
        Assert.Equal(a.ChallengeId, b.ChallengeId);
        Assert.Equal(a.Steps.Select(x => x.Step), b.Steps.Select(x => x.Step));
    }

    [Fact]
    public async Task A_challenge_cannot_be_replayed()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        var ch = await IssueAsync(client, s.Id);
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, s.Id, ch.ChallengeId)).StatusCode);
        var calls = factory.Processing.LivenessCalls;
        var again = await SubmitAsync(client, s.Id, ch.ChallengeId);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(calls, factory.Processing.LivenessCalls); // the replay never reached the measurement service
    }

    [Fact]
    public async Task Concurrent_submissions_of_one_challenge_process_exactly_once()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        var ch = await IssueAsync(client, s.Id);
        var before = factory.Processing.LivenessCalls;
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SubmitAsync(client, s.Id, ch.ChallengeId)));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(before + 1, factory.Processing.LivenessCalls);
    }

    [Fact]
    public async Task An_expired_challenge_is_rejected_and_a_new_one_can_be_issued()
    {
        var (s, client) = await AtSelfieAsync();
        var ch = await IssueAsync(client, s.Id);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            await db.LivenessAttempts.Where(a => a.ChallengeId == ch.ChallengeId)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        var calls = factory.Processing.LivenessCalls;
        var late = await SubmitAsync(client, s.Id, ch.ChallengeId);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains("CHALLENGE_EXPIRED", await CodeAsync(late));
        Assert.Equal(calls, factory.Processing.LivenessCalls);

        var status = await (await client.GetAsync(Url(s.Id, "status"))).ReadAsync<LivenessStatusDto>();
        Assert.Equal("EXPIRED", status.State);
        Assert.True(status.CanRetry);
        var next = await IssueAsync(client, s.Id);
        Assert.NotEqual(ch.ChallengeId, next.ChallengeId);
    }

    [Fact]
    public async Task A_challenge_from_another_session_or_a_made_up_id_is_unknown()
    {
        var (s1, c1) = await AtSelfieAsync();
        var (s2, c2) = await AtSelfieAsync();
        var foreign = await IssueAsync(c2, s2.Id);
        var r = await SubmitAsync(c1, s1.Id, foreign.ChallengeId);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("CHALLENGE_UNKNOWN", await CodeAsync(r));
        Assert.Equal(HttpStatusCode.Conflict, (await SubmitAsync(c1, s1.Id, Guid.NewGuid())).StatusCode);
    }

    [Fact]
    public async Task A_client_cannot_supply_an_outcome()
    {
        var (s, client) = await AtSelfieAsync();   // no PAD: the truthful outcome is INCONCLUSIVE
        var ch = await IssueAsync(client, s.Id);
        var r = await SubmitAsync(client, s.Id, ch.ChallengeId, extra: f =>
        {
            f.Add(new StringContent("LIVE_CONFIRMED"), "outcome");
            f.Add(new StringContent("true"), "isLive");
            f.Add(new StringContent("0.99"), "padScore");
            f.Add(new StringContent("TURN_LEFT,TURN_RIGHT"), "challengeSequence");
        });
        var res = await r.ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("INCONCLUSIVE", res.Liveness.Outcome);
    }

    [Fact]
    public async Task Frame_count_and_content_are_validated_without_consuming_the_challenge()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        var ch = await IssueAsync(client, s.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await SubmitAsync(client, s.Id, ch.ChallengeId, frames: 2)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SubmitAsync(client, s.Id, ch.ChallengeId, frames: 9)).StatusCode);
        var notImage = await SubmitAsync(client, s.Id, ch.ChallengeId, bytes: System.Text.Encoding.ASCII.GetBytes("this is not an image at all, just text bytes"));
        Assert.True((int)notImage.StatusCode is 400 or 415 or 422, $"got {(int)notImage.StatusCode}");
        Assert.Equal(0, factory.Processing.LivenessCalls);
        // the same challenge is still usable
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, s.Id, ch.ChallengeId)).StatusCode);
    }

    // failures

    [Fact]
    public async Task When_the_processing_service_is_down_the_attempt_is_retryable_and_nobody_is_sent_to_review()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.LiveMode = "UNAVAILABLE";
        var ch = await IssueAsync(client, s.Id);
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("INCONCLUSIVE", res.Liveness.Outcome);
        Assert.Equal("SERVICE_UNAVAILABLE", res.Liveness.ReasonCodes[0]);
        Assert.True(res.Liveness.CanRetry);
        Assert.Equal(StationKey.SELFIE_CAPTURE, res.Session.CurrentStation);
        Assert.Equal(SessionStatus.IN_PROGRESS, res.Session.Status);
        // recovery: the service comes back and a new attempt works
        factory.Processing.LiveMode = "OK";
        factory.Processing.PadAvailable = true;
        var ch2 = await IssueAsync(client, s.Id);
        Assert.Equal("LIVE_CONFIRMED", (await (await SubmitAsync(client, s.Id, ch2.ChallengeId)).ReadAsync<LivenessSubmissionResult>()).Liveness.Outcome);
    }

    [Fact]
    public async Task A_hung_measurement_call_is_cut_off_within_the_time_budget()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.LiveMode = "HANG";
        var ch = await IssueAsync(client, s.Id);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        Assert.Equal("SERVICE_UNAVAILABLE", res.Liveness.ReasonCodes[0]);
    }

    [Fact]
    public async Task Frames_the_service_cannot_decode_ask_for_a_retry()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.LiveMode = "REJECT";
        var ch = await IssueAsync(client, s.Id);
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("RETRY_REQUIRED", res.Liveness.Outcome);
    }

    [Fact]
    public async Task An_attempt_orphaned_by_a_crash_is_released_so_the_applicant_can_retry()
    {
        var (s, client) = await AtSelfieAsync();
        var ch = await IssueAsync(client, s.Id);
        // Simulate a process that died after claiming the challenge: PROCESSING since a long time ago.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            await db.LivenessAttempts.Where(a => a.ChallengeId == ch.ChallengeId)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, LivenessAttemptState.PROCESSING).SetProperty(a => a.SubmittedAt, DateTimeOffset.UtcNow.AddMinutes(-5)));
        }
        var next = await IssueAsync(client, s.Id);
        Assert.NotEqual(ch.ChallengeId, next.ChallengeId);
        Assert.Equal(2, next.AttemptNumber);
        // a PROCESSING attempt that is still within the budget keeps blocking (no double processing)
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            await db.LivenessAttempts.Where(a => a.ChallengeId == next.ChallengeId)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, LivenessAttemptState.PROCESSING).SetProperty(a => a.SubmittedAt, DateTimeOffset.UtcNow));
        }
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(Url(s.Id, "challenge"), null)).StatusCode);
    }

    [Fact]
    public async Task A_cancelled_session_accepts_no_challenge()
    {
        var (s, client) = await AtSelfieAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{s.Id}/cancel", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(Url(s.Id, "challenge"), null)).StatusCode);
    }

    [Fact]
    public async Task Challenge_endpoints_need_the_session_token()
    {
        var (s, _) = await AtSelfieAsync();
        var anon = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await anon.PostAsync(Url(s.Id, "challenge"), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anon.GetAsync(Url(s.Id, "status"))).StatusCode);
    }

    // privacy

    [Fact]
    public async Task Only_one_frame_is_kept_after_a_final_outcome_and_nothing_sensitive_reaches_logs_events_or_status()
    {
        var (s, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        var ch = await IssueAsync(client, s.Id);
        var marker = new byte[3000];
        Array.Fill(marker, (byte)0x41);
        marker[0] = 0xFF; marker[1] = 0xD8; marker[2] = 0xFF;
        var res = await (await SubmitAsync(client, s.Id, ch.ChallengeId, bytes: marker)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("LIVE_CONFIRMED", res.Liveness.Outcome);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            Assert.Single(await db.CapturedEvidence.Where(e => e.KycSessionId == s.Id && e.EvidenceType == EvidenceType.SELFIE && e.IsCurrent).ToListAsync());
            var attempt = await db.LivenessAttempts.SingleAsync(a => a.KycSessionId == s.Id);
            Assert.Equal(LivenessAttemptState.FINAL, attempt.State);
            Assert.Equal("LIVE_CONFIRMED", attempt.Outcome);
            Assert.NotNull(attempt.EvidenceId);
            Assert.DoesNotContain("landmark", attempt.ConfidenceJson ?? "", StringComparison.OrdinalIgnoreCase);
        }
        var events = await client.GetStringAsync($"/api/kyc/sessions/{s.Id}/events");
        Assert.Contains("LIVENESS_CHALLENGE_ISSUED", events);
        Assert.Contains("LIVENESS_OUTCOME", events);
        Assert.DoesNotContain("padScore", events, StringComparison.OrdinalIgnoreCase);
        var status = await client.GetStringAsync(Url(s.Id, "status"));
        Assert.DoesNotContain("padScore", status, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0.95", status);
        var b64 = Convert.ToBase64String(marker)[..64];
        Assert.DoesNotContain(factory.Logs.Lines, m => m.Contains(b64));
    }
}

public class LivenessDisabledTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    [Fact]
    public async Task Liveness_is_off_by_default_and_the_selfie_journey_is_unchanged()
    {
        var (s, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{s.Id}/start", new { })).EnsureSuccessStatusCode();
        var status = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/liveness/status")).ReadAsync<LivenessStatusDto>();
        Assert.False(status.Enabled);
        Assert.Equal("DISABLED", status.State);
        var challenge = await client.PostAsync($"/api/kyc/sessions/{s.Id}/liveness/challenge", null);
        Assert.Equal(HttpStatusCode.Conflict, challenge.StatusCode);
    }

    [Fact]
    public async Task The_default_journey_never_runs_the_seeded_face_match_and_stays_clearly_labelled_as_a_demo()
    {
        factory.Processing.Outcome = "SUCCESS";
        var (done, client, _) = await factory.CompletedSessionAsync();
        var result = await (await client.GetAsync($"/api/kyc/sessions/{done.Id}/result")).ReadAsync<KycResultDto>();
        Assert.Null(result.FaceMatch);
        Assert.DoesNotContain(result.Checks, c => c.CheckType == CheckType.FACE_MATCH);
        Assert.Contains("NOT an identity verification", result.Disclaimer);
    }
}
