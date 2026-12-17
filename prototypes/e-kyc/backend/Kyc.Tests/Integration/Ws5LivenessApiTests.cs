using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>TEST ONLY. Stands in for an approved PAD model, which does not exist.</summary>
public static class TestPad
{
    public static void Approve(IServiceCollection s) =>
        s.AddSingleton(new ApprovedVerificationModels(new HashSet<string> { "fake-pad" }, new HashSet<string>()));
}

/// <summary>Liveness as the product ships it with respect to approvals: no PAD model is approved.</summary>
public sealed class Ws5Factory : KycApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Liveness:Enabled"] = "true",
        ["Biometrics:AllowMockFaceMatch"] = "false",
    };
}

/// <summary>Workflow behaviour on scripted measurements; nothing here says anything about real faces or attacks.</summary>
public class Ws5LivenessApiTests(Ws5Factory factory) : IClassFixture<Ws5Factory>
{
    private static string Url(Guid id, string tail) => $"/api/kyc/sessions/{id}/liveness/{tail}";

    private async Task<(Guid Id, HttpClient Client)> AtSelfieAsync()
    {
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.ResetLiveness();
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private static ByteArrayContent Image(int seed)
    {
        var f = new ByteArrayContent(ApiHelpers.Jpeg(seed));
        f.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return f;
    }

    private static async Task<LivenessStreamDto> StartAsync(HttpClient c, Guid id) =>
        (await (await c.PostAsync(Url(id, "stream"), null)).ReadAsync<LivenessStreamResult>()).Liveness;

    private static Task<HttpResponseMessage> FrameAsync(HttpClient c, Guid id, Guid challenge, int sequence) =>
        c.PostAsync(Url(id, $"stream/{challenge}/frames"), new MultipartFormDataContent
        {
            { new StringContent(sequence.ToString()), "sequence" }, { Image(4000 + sequence), "frame", "frame.jpg" },
        });

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private Task<List<LivenessAttempt>> AttemptsAsync(Guid id) =>
        WithDb(db => db.LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == id).OrderBy(a => a.AttemptNumber).ToListAsync());

    private static LivenessFrameObservation Face(double yaw) => new(0, 1, 0.9, 0.2, 0, 0, yaw, 0, 120, 0, 100, [], null, 0.22);

    [Fact]
    public async Task The_assessments_of_a_finished_challenge_describe_that_attempt_and_not_an_earlier_state()
    {
        var (id, client) = await AtSelfieAsync();
        var view = await StartAsync(client, id);
        for (var sequence = 1; sequence <= 40 && view.Outcome is null; sequence++)
        {
            factory.Processing.LiveFrame = Face(view.Instruction.EndsWith("left.") ? 0.4 : view.Instruction.EndsWith("right.") ? -0.4 : 0);
            view = (await (await FrameAsync(client, id, view.ChallengeId, sequence)).ReadAsync<LivenessStreamResult>()).Liveness;
        }

        var attempt = (await AttemptsAsync(id)).Last();
        var records = await WithDb(db => db.AssessmentRecords.AsNoTracking().Where(r => r.KycSessionId == id).ToListAsync());
        var challenge = Assert.Single(records, r => r.Type == AssessmentType.ACTIVE_LIVENESS);
        Assert.Equal("CHALLENGE_COMPLETED", challenge.ReasonCode);
        Assert.False(challenge.Provider()!.Simulated);
        Assert.Equal(attempt.Id, challenge.AttemptId);
        Assert.Equal([attempt.EvidenceId!.Value.ToString()], challenge.EvidenceRefs());
        Assert.Equal("NO_APPROVED_INJECTION_DETECTOR", Assert.Single(records, r => r.Type == AssessmentType.INJECTION_REPLAY).ReasonCode);
        // A sentence was issued for this attempt, shown to the applicant while it ran, and nothing claims to have checked it.
        Assert.False(string.IsNullOrEmpty(attempt.SpokenSentence));
        var spoken = Assert.Single(records, r => r.Type == AssessmentType.SPOKEN_RESPONSE);
        Assert.Equal((CheckOutcome.UNAVAILABLE, true), (spoken.Outcome, spoken.Mandatory)); // AD-3: the gate requires it
        Assert.Contains(attempt.SpokenSentence, spoken.Explanation);
        Assert.Equal(CheckOutcome.UNAVAILABLE, Assert.Single(records, r => r.Type == AssessmentType.AUDIO_VIDEO_SYNC).Outcome);
        // Completing the movements is still not a pass.
        Assert.NotEqual(CheckOutcome.PASSED, challenge.Outcome);
    }

    [Theory]
    [InlineData(0.99)]
    [InlineData(0.01)]
    public async Task A_pad_model_nobody_approved_neither_confirms_nor_suspects_on_either_route(double score)
    {
        // The batch challenge.
        var (id, client) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        factory.Processing.PadScore = score;
        var challenge = await (await client.PostAsync(Url(id, "challenge"), null)).ReadAsync<LivenessChallengeDto>();
        var form = new MultipartFormDataContent();
        for (var i = 0; i < 6; i++) form.Add(Image(3000 + i), "frames", $"f{i}.jpg");
        var batch = await (await client.PostAsync(Url(id, $"challenge/{challenge.ChallengeId}/frames"), form)).ReadAsync<LivenessSubmissionResult>();
        Assert.Equal("INCONCLUSIVE", batch.Liveness.Outcome);
        Assert.Contains("PAD_UNAVAILABLE", batch.Liveness.ReasonCodes);
        Assert.Equal(SessionStatus.MANUAL_REVIEW, batch.Session.Status);

        // The automated challenge (no blink in this host).
        var (other, c) = await AtSelfieAsync();
        factory.Processing.PadAvailable = true;
        factory.Processing.PadScore = score;
        var view = await StartAsync(c, other);
        for (var sequence = 1; sequence <= 40 && view.Outcome is null; sequence++)
        {
            factory.Processing.LiveFrame = Face(view.Instruction.EndsWith("left.") ? 0.4 : view.Instruction.EndsWith("right.") ? -0.4 : 0);
            view = (await (await FrameAsync(c, other, view.ChallengeId, sequence)).ReadAsync<LivenessStreamResult>()).Liveness;
        }
        Assert.Equal(("INCONCLUSIVE", "PAD_UNAVAILABLE"), (view.Outcome, view.PadStatus));
        var attempt = (await AttemptsAsync(other)).Single();
        Assert.Null(attempt.PadScore);
        Assert.Equal("fake-pad", attempt.PadModelId); // what was reported stays on record
        Assert.Null(LivenessService.ReadProgress(attempt).LastHash); // no image hash outlives the attempt
    }

    [Fact]
    public async Task An_expired_attempt_is_refused_and_with_no_attempts_left_and_no_face_the_applicant_is_sent_to_a_person()
    {
        var (id, client) = await AtSelfieAsync();
        factory.Processing.LiveFrame = new LivenessFrameObservation(0, 0, null, null, null, null, null, null, null, null, null, ["NO_FACE"], null);
        LivenessStreamResult last = null!;
        for (var n = 1; n <= 3; n++)
        {
            var view = await StartAsync(client, id);
            (await FrameAsync(client, id, view.ChallengeId, 1)).EnsureSuccessStatusCode();
            Assert.NotNull(LivenessService.ReadProgress((await AttemptsAsync(id)).Last()).LastHash);
            await WithDb(db => db.LivenessAttempts.Where(a => a.ChallengeId == view.ChallengeId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
            last = await (await FrameAsync(client, id, view.ChallengeId, 2)).ReadAsync<LivenessStreamResult>();
            Assert.Equal("RETRY_REQUIRED", last.Liveness.Outcome);
            Assert.Equal(n < 3, last.Liveness.CanRetry);
            Assert.Contains("CHALLENGE_ALREADY_USED", await (await FrameAsync(client, id, view.ChallengeId, 3)).Content.ReadAsStringAsync());
        }

        Assert.Contains("Ask a person", last.Liveness.Message);
        Assert.DoesNotContain("try again", last.Liveness.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(last.Session!.IsTerminal); // never a rejection
        Assert.All(await AttemptsAsync(id), a => Assert.Null(LivenessService.ReadProgress(a).LastHash));
        Assert.Contains("LIVENESS_ATTEMPTS_EXHAUSTED", await (await client.PostAsync(Url(id, "stream"), null)).Content.ReadAsStringAsync());

        var assisted = await (await client.PostAsync(Url(id, "assist"), new MultipartFormDataContent { { Image(5000), "frame", "f.jpg" } }))
            .ReadAsync<LivenessStreamResult>();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, assisted.Session!.Status);
    }
}
