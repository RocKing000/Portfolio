using System.Net;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kyc.Tests.Integration;

/// <summary>
/// Liveness on, a settable clock, and one presentation-attack model approved inside this host only, so that an attempt can
/// produce a pass that a later attempt then has to take away.
/// </summary>
public sealed class AttemptFactory : KycApiFactory
{
    // Started in the past: tests move it forward, and a token stamped by it must not be "not yet valid" to the server.
    public FakeClock Clock { get; } = new(DateTimeOffset.UtcNow.AddMinutes(-45));

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Liveness:Enabled"] = "true",
        ["Biometrics:AllowMockFaceMatch"] = "false",
        ["FaceMatch:Enabled"] = "true",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            TestPad.Approve(s);
        });
    }
}

/// <summary>
/// The attempt lifecycle as an applicant and a reviewer drive it. Every transition goes through an endpoint; the database is
/// only read. Measurements are scripted and say nothing about real faces or attacks.
/// </summary>
public sealed class AttemptEndpointTests(AttemptFactory factory) : IClassFixture<AttemptFactory>
{
    private static readonly string[] AttemptBound = ["ACTIVE_LIVENESS", "SPOKEN_RESPONSE", "PRESENTATION_ATTACK", "INJECTION_REPLAY"];

    private static string Url(Guid id, string tail) => $"/api/kyc/sessions/{id}/liveness/{tail}";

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

    private static Task<HttpResponseMessage> BatchAsync(HttpClient c, Guid id, Guid challenge)
    {
        var form = new MultipartFormDataContent();
        for (var i = 0; i < 6; i++) form.Add(Image(3000 + i), "frames", $"f{i}.jpg");
        return c.PostAsync(Url(id, $"challenge/{challenge}/frames"), form);
    }

    private async Task<LivenessStreamDto> CompleteAsync(HttpClient c, Guid id, LivenessStreamDto view)
    {
        for (var sequence = view.NextSequence; sequence <= 40 && view.Outcome is null; sequence++)
        {
            var yaw = view.Instruction.EndsWith("left.") ? 0.4 : view.Instruction.EndsWith("right.") ? -0.4 : 0;
            factory.Processing.LiveFrame = new(0, 1, 0.9, 0.2, 0, 0, yaw, 0, 120, 0, 100, [], null, 0.22);
            view = (await (await FrameAsync(c, id, view.ChallengeId, sequence)).ReadAsync<LivenessStreamResult>()).Liveness;
        }
        Assert.NotNull(view.Outcome);
        return view;
    }

    private async Task<(Guid Id, HttpClient Client)> AtSelfieAsync(bool pad = true)
    {
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.ResetLiveness();
        factory.Processing.PadAvailable = pad;
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    private async Task<T> WithScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    private Task<List<LivenessAttempt>> AttemptsAsync(Guid id) => WithScope(s => s.GetRequiredService<KycDbContext>()
        .LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == id).OrderBy(a => a.AttemptNumber).ToListAsync());

    private Task<IReadOnlyList<string>> GateAsync(Guid id) =>
        WithScope(s => s.GetRequiredService<IAutomatedApprovalGate>().BlockersAsync(id, default));

    private static async Task<CaseAssessmentsDto> AssessmentsAsync(HttpClient staff, Guid id)
    {
        var response = await staff.GetAsync($"/api/reviews/{id}/assessments");
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()} {response.Headers.WwwAuthenticate}");
        return await response.ReadAsync<CaseAssessmentsDto>();
    }

    private static async Task<BiometricReviewDto> PanelAsync(HttpClient staff, Guid id) =>
        (await (await staff.GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>()).Biometrics!;

    private static AssessmentItemDto Item(CaseAssessmentsDto view, string type) =>
        view.Items.Single(i => i.Assessment.AssessmentType.ToString() == type);

    private static async Task RefusedAsync(HttpResponseMessage response, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.False(response.IsSuccessStatusCode, body);
        Assert.Contains(code, body);
    }

    private static async Task AskForNewSelfieAsync(HttpClient admin, Guid id) =>
        (await admin.PostAsJsonAsync($"/api/reviews/{id}/actions", new ReviewActionRequest(ReviewAction.REQUEST_INFO,
            "The selfie is not clear enough to compare", RecaptureTarget.SELFIE, "Please retake your selfie"), ApiHelpers.Json))
            .EnsureSuccessStatusCode();

    /// <summary>Attempt A finished with a pass, the case reviewed, and the reviewer has asked for a new selfie.</summary>
    private async Task<(Guid Id, HttpClient Client, HttpClient Admin, Guid ChallengeA)> AfterAAsync()
    {
        var (id, client) = await AtSelfieAsync();
        var a = await CompleteAsync(client, id, await StartAsync(client, id));
        Assert.Equal("LIVE_CONFIRMED", a.Outcome);
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

        var view = await AssessmentsAsync(admin, id);
        Assert.Null(Item(view, "PRESENTATION_ATTACK").Problem);
        var blockers = await admin.BlockerIdsAsync(id);
        Assert.DoesNotContain(blockers, b => b.Contains("PRESENTATION_ATTACK") || b.Contains(AutomatedApprovalGate.NoPad));

        await AskForNewSelfieAsync(admin, id);
        return (id, client, admin, a.ChallengeId);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task A_newer_attempt_stays_authoritative_until_and_after_it_is_completed(bool batch, bool lastHasPad)
    {
        var (id, client, admin, challengeA) = await AfterAAsync();

        // B is started and left.
        var b = batch
            ? (await (await client.PostAsync(Url(id, "challenge"), null)).ReadAsync<LivenessChallengeDto>()).ChallengeId
            : (await StartAsync(client, id)).ChallengeId;
        Assert.NotEqual(challengeA, b);
        await AssertOnlyHistoryAsync(id, admin);

        // The reviewer's page: B is the current attempt and has no score; A's is listed as history.
        var panel = await PanelAsync(admin, id);
        Assert.Equal((2, "ISSUED"), (panel.CurrentAttempt!.Number, panel.CurrentAttempt.State));
        Assert.Null(panel.Pad);
        Assert.Null(panel.CurrentAttempt.Pad);
        var earlier = Assert.Single(panel.EarlierAttempts);
        Assert.Equal((1, 0.95), (earlier.Number, earlier.Pad!.AchievedScore));
        Assert.All(panel.FaceComparisons, c => Assert.False(c.Current));
        var shown = await AssessmentsAsync(admin, id);
        Assert.All(AttemptBound, t => Assert.True(Item(shown, t).Historical));

        // Late or repeated submissions for A, on both routes.
        await RefusedAsync(await FrameAsync(client, id, challengeA, 99), "CHALLENGE_ALREADY_USED");
        await RefusedAsync(await BatchAsync(client, id, challengeA), "CHALLENGE_UNKNOWN");
        // A plain capture cannot stand in for the check.
        await RefusedAsync(await client.LegacyCaptureAsync(id, EvidenceType.SELFIE), "LIVENESS_REQUIRED");
        await AssertOnlyHistoryAsync(id, admin);

        // No decision can be taken on the reopened case, by any action.
        var evidence = await factory.CurrentEvidenceAsync(id);
        await RefusedAsync(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: evidence), "NOT_AWAITING_REVIEW");
        await RefusedAsync(await factory.RequestExceptionAsync(admin, id, evidence: evidence, excepted: []), "NOT_AWAITING_REVIEW");
        await RefusedAsync(await (await factory.ApproverAsync()).ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: evidence), "");
        await RefusedAsync(await admin.PostAsync($"/api/reviews/{id}/assessments/refresh", null), "NOT_AWAITING_REVIEW");

        // B runs out of time and is retried.
        factory.Clock.Advance(TimeSpan.FromMinutes(3));
        if (batch) await RefusedAsync(await BatchAsync(client, id, b), "CHALLENGE_EXPIRED");
        else (await FrameAsync(client, id, b, 1)).EnsureSuccessStatusCode();
        await AssertOnlyHistoryAsync(id, admin);

        factory.Processing.PadAvailable = lastHasPad;
        var c = await CompleteAsync(client, id, await StartAsync(client, id));
        var attempts = await AttemptsAsync(id);
        Assert.Equal(3, attempts.Count);
        Assert.Equal(c.ChallengeId, attempts[^1].ChallengeId);

        var view = await AssessmentsAsync(admin, id);
        Assert.All(AttemptBound, t => Assert.Equal(attempts[^1].Id.ToString(), Item(view, t).Assessment.AttemptId));
        // The new result stands on its own: A's pass does not fill in for a check C did not pass.
        Assert.Equal(lastHasPad, Item(view, "PRESENTATION_ATTACK").Problem is null);
        Assert.Equal(lastHasPad, !(await admin.BlockerIdsAsync(id)).Any(x => x.Contains(AutomatedApprovalGate.NoPad)));
        Assert.Equal(await GateAsync(id) is var gate && gate.Contains(AutomatedApprovalGate.NoPad), !lastHasPad);
        Assert.All(AttemptBound, t => Assert.False(Item(view, t).Historical));
        panel = await PanelAsync(admin, id);
        Assert.Equal((3, "FINAL"), (panel.CurrentAttempt!.Number, panel.CurrentAttempt.State));
        Assert.Equal(lastHasPad ? 0.95 : (double?)null, panel.Pad!.AchievedScore);
        Assert.Equal([1, 2], panel.EarlierAttempts.Select(a => a.Number));
        Assert.NotEmpty(panel.FaceComparisons);
        Assert.All(panel.FaceComparisons, c => Assert.True(c.Current));
        // A's record is still there.
        var kept = await WithScope(s => s.GetRequiredService<KycDbContext>().AssessmentRecords.AsNoTracking()
            .Where(r => r.KycSessionId == id && r.AttemptId == attempts[0].Id && r.Outcome == CheckOutcome.PASSED).CountAsync());
        Assert.Equal(1, kept);
    }

    /// <summary>A newer attempt is open or has failed: A's answers are on record and count for nothing, everywhere.</summary>
    private async Task AssertOnlyHistoryAsync(Guid id, HttpClient admin)
    {
        var view = await AssessmentsAsync(admin, id);
        Assert.False(view.AllMandatorySatisfied);
        Assert.All(AttemptBound, t => Assert.NotNull(Item(view, t).Problem));
        Assert.Equal("MISMATCHED", Item(view, "PRESENTATION_ATTACK").Problem);
        var gate = await GateAsync(id);
        Assert.Contains("ASSESSMENT_PRESENTATION_ATTACK_MISMATCHED", gate);
        Assert.Contains(AutomatedApprovalGate.NoPad, gate);
        var session = await WithScope(s => s.GetRequiredService<KycDbContext>().KycSessions.AsNoTracking().SingleAsync(x => x.Id == id));
        Assert.Equal((SessionStatus.IN_PROGRESS, VerificationOutcome.PENDING), (session.Status, session.Outcome));
    }

    [Fact]
    public async Task No_second_attempt_is_started_while_one_is_still_being_measured()
    {
        var (id, client) = await AtSelfieAsync();
        var a = (await (await client.PostAsync(Url(id, "challenge"), null)).ReadAsync<LivenessChallengeDto>()).ChallengeId;
        HttpResponseMessage? stream = null, assist = null, batch = null;
        factory.Processing.WhileMeasuring = async () =>
        {
            stream = await client.PostAsync(Url(id, "stream"), null);
            batch = await client.PostAsync(Url(id, "challenge"), null);
            assist = await client.PostAsync(Url(id, "assist"), new MultipartFormDataContent { { Image(5001), "frame", "f.jpg" } });
        };

        var finished = await BatchAsync(client, id, a);
        Assert.True(finished.IsSuccessStatusCode, $"{(int)finished.StatusCode} {stream?.StatusCode} {batch?.StatusCode} {assist?.StatusCode} "
            + $"attempts={string.Join(';', (await AttemptsAsync(id)).Select(x => $"{x.AttemptNumber}:{x.State}"))} "
            + string.Join(" | ", factory.Logs.Lines.Where(m => m.Contains("Exception")).TakeLast(3)));

        await RefusedAsync(stream!, "LIVENESS_IN_PROGRESS");
        await RefusedAsync(batch!, "LIVENESS_IN_PROGRESS");
        await RefusedAsync(assist!, "LIVENESS_IN_PROGRESS");
        Assert.Single(await AttemptsAsync(id));
    }
}
