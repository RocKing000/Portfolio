using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Liveness;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

public sealed class StreamLivenessFactory : KycApiFactory
{
    protected override bool ExceptionsUnrestricted => true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(TestPad.Approve);
    }

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Liveness:Enabled"] = "true",
        ["Liveness:BlinkExperimental"] = "true",
        ["Liveness:AssessmentTimeoutSeconds"] = "2",
        ["Biometrics:AllowMockFaceMatch"] = "false",
    };
}

/// <summary>
/// The automated challenge and capture through the real API and database. Measurements are scripted by the fake processing
/// service: these tests prove the workflow, not that real blinks, head turns or attacks are recognised.
/// </summary>
public class LivenessStreamApiTests(StreamLivenessFactory factory) : IClassFixture<StreamLivenessFactory>
{
    private sealed record Check(Guid SessionId, HttpClient Client)
    {
        public LivenessStreamDto Stream { get; set; } = null!;
        public SessionStateDto? Session { get; set; }
        public int Sequence { get; set; }
    }

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private static string Url(Guid id, string tail) => $"/api/kyc/sessions/{id}/liveness/{tail}";

    private async Task<Check> AtSelfieAsync()
    {
        var p = factory.Processing;
        p.Outcome = "SUCCESS";
        p.AnalyzeAction = "PROCEED";
        p.ResetLiveness();
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return new Check(state.Id, client);
    }

    private static async Task StartAsync(Check c)
    {
        var r = await c.Client.PostAsync(Url(c.SessionId, "stream"), null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        c.Stream = (await r.ReadAsync<LivenessStreamResult>()).Liveness;
        c.Sequence = c.Stream.NextSequence - 1;
    }

    private static MultipartFormDataContent Form(byte[] bytes, int? sequence)
    {
        var form = new MultipartFormDataContent();
        if (sequence is { } s) form.Add(new StringContent(s.ToString()), "sequence");
        var f = new ByteArrayContent(bytes);
        f.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(f, "frame", "frame.jpg");
        return form;
    }

    private Task<HttpResponseMessage> PostFrameAsync(Check c, int sequence, byte[]? bytes = null) =>
        c.Client.PostAsync(Url(c.SessionId, $"stream/{c.Stream.ChallengeId}/frames"), Form(bytes ?? ApiHelpers.Jpeg(), sequence));

    private static LivenessFrameObservation Observation(double yaw = 0, double? eyes = 0.22, int faces = 1) =>
        new(0, faces, 0.9, 0.2, 0, 0, yaw, 0, 120, 0, 100, faces == 0 ? ["NO_FACE"] : [], null, eyes);

    private async Task SendAsync(Check c, LivenessFrameObservation observation, int times = 1)
    {
        for (var i = 0; i < times && c.Stream.Outcome is null; i++)
        {
            factory.Processing.LiveFrame = observation;
            var r = await PostFrameAsync(c, ++c.Sequence);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var body = await r.ReadAsync<LivenessStreamResult>();
            c.Stream = body.Liveness;
            c.Session = body.Session ?? c.Session;
        }
    }

    /// <summary>A cooperative applicant: does what the instruction on screen says until the server has captured.</summary>
    private async Task FollowInstructionsAsync(Check c)
    {
        for (var guard = 0; guard < 30 && c.Stream.Outcome is null; guard++)
        {
            switch (c.Stream.Instruction)
            {
                case var i when i.StartsWith("Blink"):
                    await SendAsync(c, Observation(), 1);
                    await SendAsync(c, Observation(eyes: 0.04), 2);
                    await SendAsync(c, Observation(), 1);
                    break;
                case "Slowly turn your head left.": await SendAsync(c, Observation(0.4, null), 2); break;
                case "Slowly turn your head right.": await SendAsync(c, Observation(-0.4, null), 2); break;
                default: await SendAsync(c, Observation(), 2); break;
            }
        }
        Assert.NotNull(c.Stream.Outcome);
    }

    private Task<int> SelfieCountAsync(Guid id) =>
        WithDb(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.EvidenceType == EvidenceType.SELFIE));

    private Task<Kyc.API.Entities.LivenessAttempt> LastAttemptAsync(Guid id) =>
        WithDb(db => db.LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == id).OrderBy(a => a.AttemptNumber).LastAsync());

    /// <summary>Makes the current instruction look as if it was given a minute ago.</summary>
    private Task<int> ExpireStepAsync(Guid id) => WithDb(async db =>
    {
        var a = await db.LivenessAttempts.Where(x => x.KycSessionId == id).OrderBy(x => x.AttemptNumber).LastAsync();
        var json = JsonNode.Parse(a.ProgressJson!)!;
        json["stepStartedAt"] = JsonValue.Create(DateTimeOffset.UtcNow.AddMinutes(-1));
        a.ProgressJson = json.ToJsonString();
        return await db.SaveChangesAsync();
    });

    // the complete check

    [Fact]
    public async Task The_server_captures_the_selfie_itself_and_without_pad_a_person_decides()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        Assert.Equal((0, 3), (c.Stream.CompletedActions, c.Stream.TotalActions));
        Assert.Null(c.Stream.Action); // nothing is revealed before the applicant is in position
        Assert.Equal(0, await SelfieCountAsync(c.SessionId));

        await FollowInstructionsAsync(c);

        // Only frame posts were made: no capture request, no submit, no shutter.
        Assert.True(c.Stream is { Captured: true, State: "LIVENESS_INCONCLUSIVE", Outcome: "INCONCLUSIVE", PadStatus: "PAD_UNAVAILABLE" });
        Assert.Equal(SessionStatus.MANUAL_REVIEW, c.Session!.Status);
        Assert.Equal(1, await SelfieCountAsync(c.SessionId));
        var attempt = await LastAttemptAsync(c.SessionId);
        Assert.True(attempt is { State: LivenessAttemptState.FINAL, ChallengeCompleted: true });
        Assert.NotNull(attempt.EvidenceId);
        var progress = LivenessService.ReadProgress(attempt);
        Assert.Equal(progress.Actions, progress.Observed.Select(o => o.Action));
        Assert.Contains("PAD_UNAVAILABLE", attempt.ReasonCodesJson);
        var all = await c.Client.GetStringAsync($"/api/kyc/sessions/{c.SessionId}/result");
        Assert.DoesNotContain("LIVE_CONFIRMED", all);

        // The finished attempt accepts nothing more.
        Assert.Contains("SESSION_CLOSED", await (await PostFrameAsync(c, c.Sequence + 1)).Content.ReadAsStringAsync()
            is var body && body.Contains("CHALLENGE_ALREADY_USED") ? "SESSION_CLOSED" : body);
        Assert.Equal(1, await SelfieCountAsync(c.SessionId));

        // Pending review keeps the selfie; the reviewer's decision destroys it with the rest.
        Assert.Equal(3, await WithDb(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == c.SessionId && e.DeletedAt == null)));
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        (await factory.ApproveByExceptionAsync(admin, c.SessionId)).EnsureSuccessStatusCode();
        Assert.Equal(0, await WithDb(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == c.SessionId && e.DeletedAt == null)));
    }

    [Theory]
    [InlineData(0.95, "LIVE_CONFIRMED", "PAD_CONFIRMED")]
    [InlineData(0.5, "INCONCLUSIVE", "PAD_NOT_CONFIRMED")]
    [InlineData(0.05, "SPOOF_SUSPECTED", "PAD_NOT_CONFIRMED")]
    public async Task The_pad_interface_alone_decides_what_a_completed_challenge_may_become(double score, string outcome, string pad)
    {
        // A stand-in for a validated PAD model, which does not exist in this build.
        var c = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        factory.Processing.PadScore = score;
        await StartAsync(c);
        await FollowInstructionsAsync(c);
        Assert.Equal((outcome, pad), (c.Stream.Outcome, c.Stream.PadStatus));
        // Whatever it reports, a PAD model nobody approved never approves the case.
        Assert.NotEqual(SessionStatus.COMPLETED, c.Session!.Status);
    }

    // what must not pass

    [Fact]
    public async Task Old_or_repeated_frames_are_not_counted()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        factory.Processing.LiveFrame = Observation();
        var same = ApiHelpers.Jpeg();
        Assert.Equal(HttpStatusCode.OK, (await PostFrameAsync(c, 5, same)).StatusCode);
        var stale = await PostFrameAsync(c, 5);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("STALE_FRAME", await stale.Content.ReadAsStringAsync());
        for (var i = 6; i < 12; i++) await PostFrameAsync(c, i, same);
        var progress = LivenessService.ReadProgress(await LastAttemptAsync(c.SessionId));
        Assert.Equal((1, StreamPhase.NEUTRAL, 11), (progress.Frames, progress.Phase, progress.LastSequence));
    }

    [Fact]
    public async Task A_missing_face_is_reported_and_nothing_is_captured()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        await SendAsync(c, Observation(faces: 0), 5);
        Assert.Equal("FACE_NOT_DETECTED", c.Stream.State);
        await SendAsync(c, Observation(faces: 2), 2);
        Assert.Equal("Make sure only you are in the frame.", c.Stream.Hint);
        Assert.Equal(0, await SelfieCountAsync(c.SessionId));
    }

    [Fact]
    public async Task A_timed_out_attempt_can_be_retried_with_a_different_order_and_the_last_one_goes_to_a_person()
    {
        var c = await AtSelfieAsync();
        var orders = new List<string>();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await StartAsync(c);
            Assert.Equal(attempt, c.Stream.AttemptNumber);
            orders.Add((await LastAttemptAsync(c.SessionId)).ChallengeSequence);
            await SendAsync(c, Observation(), 1);
            await ExpireStepAsync(c.SessionId);
            await SendAsync(c, Observation(), 1);
            if (attempt < 3)
            {
                Assert.True(c.Stream is { State: "CHALLENGE_FAILED", CanRetry: true, Captured: false });
                Assert.Equal(0, await SelfieCountAsync(c.SessionId));
            }
        }
        Assert.All(orders.Zip(orders.Skip(1)), pair => Assert.NotEqual(pair.First, pair.Second));
        Assert.True(c.Stream is { Captured: true, Outcome: "INCONCLUSIVE" });
        Assert.Equal(SessionStatus.MANUAL_REVIEW, c.Session!.Status);
        Assert.Contains("ATTEMPTS_EXHAUSTED", (await LastAttemptAsync(c.SessionId)).ReasonCodesJson);
    }

    [Fact]
    public async Task Reloading_resumes_the_same_attempt_from_the_start_of_the_actions()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        var first = await LastAttemptAsync(c.SessionId);
        await SendAsync(c, Observation(), 3);
        await StartAsync(c);
        var again = await LastAttemptAsync(c.SessionId);
        Assert.Equal((first.ChallengeId, first.ChallengeSequence, first.ExpiresAt), (again.ChallengeId, again.ChallengeSequence, again.ExpiresAt));
        var progress = LivenessService.ReadProgress(again);
        Assert.Equal((0, StreamPhase.NEUTRAL, 3), (progress.Index, progress.Phase, progress.LastSequence));
    }

    [Fact]
    public async Task A_challenge_is_bound_to_its_session_and_the_batch_route_cannot_skip_the_blink()
    {
        var one = await AtSelfieAsync();
        await StartAsync(one);
        var other = await AtSelfieAsync();
        await StartAsync(other);
        var r = await other.Client.PostAsync(Url(other.SessionId, $"stream/{one.Stream.ChallengeId}/frames"), Form(ApiHelpers.Jpeg(), 1));
        Assert.Contains("CHALLENGE_UNKNOWN", await r.Content.ReadAsStringAsync());
        var foreign = await other.Client.PostAsync(Url(one.SessionId, "stream"), null);
        Assert.False(foreign.IsSuccessStatusCode);
        var batch = await one.Client.PostAsync(Url(one.SessionId, "challenge"), null);
        Assert.Contains("LIVENESS_BATCH_DISABLED", await batch.Content.ReadAsStringAsync());
        Assert.Contains("LIVENESS_REQUIRED", await (await one.Client.CaptureAsync(one.SessionId, EvidenceType.SELFIE)).Content.ReadAsStringAsync());
    }

    // trouble

    [Fact]
    public async Task An_unavailable_analysis_service_pauses_the_check_without_failing_it()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        factory.Processing.LiveMode = "UNAVAILABLE";
        await SendAsync(c, Observation(), 2);
        Assert.Equal("One moment…", c.Stream.Hint);
        factory.Processing.LiveMode = "OK";
        await FollowInstructionsAsync(c);
        Assert.True(c.Stream.Captured);
    }

    [Fact]
    public async Task A_failed_save_loses_nothing_and_stores_no_duplicate()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        var trigger = $"TR_FailSelfie_{c.SessionId:N}";
#pragma warning disable EF1002 // identifiers built from a Guid inside a test database
        await WithDb(db => db.Database.ExecuteSqlRawAsync(
            $"CREATE TRIGGER {trigger} ON CapturedEvidence AFTER INSERT AS IF EXISTS (SELECT 1 FROM inserted WHERE KycSessionId = '{c.SessionId}' AND EvidenceType = 'SELFIE') THROW 50000, 'injected', 1;"));
        var failed = false;
        try
        {
            for (var i = 0; i < 40 && !failed; i++)
            {
                var instruction = c.Stream.Instruction;
                factory.Processing.LiveFrame = instruction.StartsWith("Blink") ? Observation(eyes: i % 4 is 1 or 2 ? 0.04 : 0.22)
                    : instruction.EndsWith("left.") ? Observation(0.4, null) : instruction.EndsWith("right.") ? Observation(-0.4, null) : Observation();
                var r = await PostFrameAsync(c, ++c.Sequence);
                failed = !r.IsSuccessStatusCode;
                if (!failed) c.Stream = (await r.ReadAsync<LivenessStreamResult>()).Liveness;
            }
        }
        finally { await WithDb(db => db.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};")); }
#pragma warning restore EF1002
        Assert.True(failed);
        Assert.Equal(0, await SelfieCountAsync(c.SessionId));
        Assert.False(Directory.Exists(Path.Combine(factory.StoragePath, "selfies", c.SessionId.ToString("N")))
            && Directory.GetFiles(Path.Combine(factory.StoragePath, "selfies", c.SessionId.ToString("N"))).Length > 0);

        await SendAsync(c, Observation(), 3);
        Assert.True(c.Stream.Captured);
        Assert.Equal(1, await SelfieCountAsync(c.SessionId));
    }

    // the route for someone who cannot do the actions

    [Fact]
    public async Task Asking_for_a_person_sends_one_photo_to_review_and_never_passes_or_rejects()
    {
        var c = await AtSelfieAsync();
        await StartAsync(c);
        factory.Processing.LiveFrame = Observation(faces: 2);
        var two = await c.Client.PostAsync(Url(c.SessionId, "assist"), Form(ApiHelpers.Jpeg(), null));
        Assert.Contains("FACE_REQUIRED", await two.Content.ReadAsStringAsync());
        factory.Processing.CaptureIssues = ["TOO_DARK"];
        var dark = await c.Client.PostAsync(Url(c.SessionId, "assist"), Form(ApiHelpers.Jpeg(), null));
        Assert.Contains("CAPTURE_NOT_USABLE", await dark.Content.ReadAsStringAsync());
        Assert.Equal(0, await SelfieCountAsync(c.SessionId));

        // A face the detector cannot find is exactly what this route is for.
        factory.Processing.CaptureIssues = ["NO_FACE"];
        factory.Processing.LiveFrame = Observation(faces: 0);
        factory.Processing.PadAvailable = true; // even a perfect PAD score cannot turn this route into a pass
        var r = await (await c.Client.PostAsync(Url(c.SessionId, "assist"), Form(ApiHelpers.Jpeg(), null))).ReadAsync<LivenessStreamResult>();
        Assert.True(r.Liveness is { Captured: true, Outcome: "INCONCLUSIVE" });
        Assert.Equal(SessionStatus.MANUAL_REVIEW, r.Session!.Status);
        Assert.Contains("ASSISTED_REVIEW_REQUESTED", (await LastAttemptAsync(c.SessionId)).ReasonCodesJson);
        Assert.Equal(1, await WithDb(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == c.SessionId
            && e.EventType == Kyc.API.Models.KycEventType.ASSISTED_REVIEW_REQUESTED)));
        factory.Processing.CaptureIssues = [];
    }

    [Fact]
    public async Task Without_liveness_asking_for_a_person_still_ends_in_review()
    {
        using var plain = new RetainedEvidenceFactory();
        var (state, client) = await plain.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();

        plain.Processing.CaptureIssues = ["NO_FACE"];
        var r = await (await client.PostAsync(Url(state.Id, "assist"), Form(ApiHelpers.Jpeg(), null))).ReadAsync<LivenessStreamResult>();

        Assert.Equal(SessionStatus.MANUAL_REVIEW, r.Session!.Status);
        Assert.True(r.Session.ManualReviewRequired);
        // The simulated liveness and face checks are not run, so nothing can look like a pass.
        using var scope = plain.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Kyc.API.Data.KycDbContext>();
        Assert.False(await db.VerificationResults.AnyAsync(v => v.KycSessionId == state.Id
            && (v.CheckType == Kyc.API.Models.CheckType.LIVENESS || v.CheckType == Kyc.API.Models.CheckType.FACE_MATCH)));
    }

    [Fact]
    public async Task Asking_for_a_person_works_while_face_detection_is_down_and_still_needs_a_decision()
    {
        using var plain = new RetainedEvidenceFactory();
        var (state, client) = await plain.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();

        plain.Processing.Outcome = "UNAVAILABLE";
        var r = await (await client.PostAsync(Url(state.Id, "assist"), Form(ApiHelpers.Jpeg(), null))).ReadAsync<LivenessStreamResult>();

        Assert.True(r.Session!.ManualReviewRequired);
        Assert.NotEqual(SessionStatus.COMPLETED, r.Session.Status);
        using var scope = plain.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Kyc.API.Data.KycDbContext>();
        Assert.Equal(1, await db.CapturedEvidence.CountAsync(e => e.KycSessionId == state.Id && e.EvidenceType == EvidenceType.SELFIE));
    }

    [Fact]
    public async Task The_automated_check_is_off_unless_enabled()
    {
        using var plain = new RetainedEvidenceFactory();
        var (state, client) = await plain.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        var r = await client.PostAsync(Url(state.Id, "stream"), null);
        Assert.Contains("LIVENESS_DISABLED", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_shipped_configuration_has_the_automated_check_with_blink_on()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Kyc.slnx"))) dir = dir.Parent;
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "Kyc.API", "appsettings.json")));
        var liveness = json.RootElement.GetProperty("Liveness");
        Assert.True(liveness.GetProperty("Enabled").GetBoolean());
        Assert.True(liveness.GetProperty("BlinkExperimental").GetBoolean());
    }
}
