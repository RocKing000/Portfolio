using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;
using Kyc.API.Services.Liveness;

namespace Kyc.Tests.Unit;

/// <summary>
/// The decision rules, with synthetic measurements. These prove the POLICY mapping only; they say nothing about how well any
/// detector or PAD model performs on real people.
/// </summary>
public class LivenessPolicyTests
{
    private static readonly LivenessOptions O = new();
    private static readonly string[] Seq = ["TURN_LEFT", "TURN_RIGHT"];

    private static LivenessFrameObservation F(int i, double? pad = null, int faces = 1, params string[] issues) =>
        new(i, faces, 0.9, 0.2, 0, 0, 0.0, 0, 120, 0, 80, [.. issues], pad);

    private static LivenessAssessResponse R(IEnumerable<LivenessFrameObservation> frames, bool padAvailable, bool challengeDone = true, string[]? steps = null) => new()
    {
        Status = "SUCCESS", Provider = "yunet",
        Pad = padAvailable ? new(true, null, "pad-x", "1") : new(false, "PAD_MODEL_NOT_INSTALLED", null, null),
        Frames = frames.ToList(),
        ChallengeSteps = (steps ?? Seq).Select(s => new LivenessChallengeStep(s, challengeDone, challengeDone ? 2 : 0)).ToList(),
    };

    private static IEnumerable<LivenessFrameObservation> Good(double? pad, int n = 6) => Enumerable.Range(0, n).Select(i => F(i, pad));

    [Fact]
    public void A_completed_challenge_and_good_quality_are_never_enough_without_a_pad_model()
    {
        var d = LivenessPolicy.Decide(R(Good(null), padAvailable: false), Seq, O, 6);
        Assert.Equal(LivenessOutcome.INCONCLUSIVE, d.Outcome);
        Assert.Equal(LivenessReasons.PadUnavailable, d.PrimaryReason);
        Assert.True(d.ChallengeCompleted);   // reported honestly, but it does not confirm liveness
    }

    [Fact]
    public void Pad_score_present_but_pad_flagged_unavailable_is_still_inconclusive()
    {
        // Defence in depth: a stray score cannot unlock LIVE_CONFIRMED when the service says no verified model is installed.
        var d = LivenessPolicy.Decide(R(Good(0.99), padAvailable: false), Seq, O, 6);
        Assert.Equal(LivenessOutcome.INCONCLUSIVE, d.Outcome);
    }

    [Fact]
    public void Live_is_confirmed_only_with_pad_and_challenge_and_quality()
    {
        var d = LivenessPolicy.Decide(R(Good(0.95), padAvailable: true), Seq, O, 6);
        Assert.Equal(LivenessOutcome.LIVE_CONFIRMED, d.Outcome);
        Assert.Contains(LivenessReasons.PadBonaFide, d.Reasons);
    }

    [Fact]
    public void A_completed_challenge_cannot_override_a_low_pad_result()
    {
        var d = LivenessPolicy.Decide(R(Good(0.05), padAvailable: true), Seq, O, 6);
        Assert.Equal(LivenessOutcome.SPOOF_SUSPECTED, d.Outcome);
        Assert.True(d.ChallengeCompleted);
    }

    [Fact]
    public void Borderline_pad_is_inconclusive_not_a_verdict()
    {
        var d = LivenessPolicy.Decide(R(Good(0.5), padAvailable: true), Seq, O, 6);
        Assert.Equal(LivenessOutcome.INCONCLUSIVE, d.Outcome);
        Assert.Equal(LivenessReasons.PadScoreBorderline, d.PrimaryReason);
    }

    [Fact]
    public void A_single_low_pad_frame_is_not_enough_for_spoof_suspected()
    {
        var frames = Good(0.95).Select((f, i) => i == 0 ? f with { PadScore = 0.01 } : f);
        Assert.Equal(LivenessOutcome.LIVE_CONFIRMED, LivenessPolicy.Decide(R(frames, true), Seq, O, 6).Outcome);
    }

    [Fact]
    public void Challenge_not_observed_requires_a_retry_even_with_a_good_pad_score()
    {
        var d = LivenessPolicy.Decide(R(Good(0.99), true, challengeDone: false), Seq, O, 6);
        Assert.Equal(LivenessOutcome.RETRY_REQUIRED, d.Outcome);
        Assert.Equal(LivenessReasons.ChallengeNotObserved, d.PrimaryReason);
        Assert.False(d.ChallengeCompleted);
    }

    [Fact]
    public void Steps_reported_in_a_different_order_than_issued_do_not_count()
    {
        var d = LivenessPolicy.Decide(R(Good(0.99), true, steps: ["TURN_RIGHT", "TURN_LEFT"]), Seq, O, 6);
        Assert.Equal(LivenessOutcome.RETRY_REQUIRED, d.Outcome);
    }

    [Theory]
    [InlineData("NO_FACE", 0, LivenessReasons.NoFace)]
    [InlineData("MULTIPLE_FACES", 2, LivenessReasons.MultipleFaces)]
    [InlineData("POOR_LIGHT", 1, LivenessReasons.PoorLight)]
    [InlineData("BLURRY", 1, LivenessReasons.Blurry)]
    public void Unusable_frames_ask_for_a_retry_with_one_actionable_reason(string issue, int faces, string expected)
    {
        var d = LivenessPolicy.Decide(R(Enumerable.Range(0, 6).Select(i => F(i, 0.9, faces, issue)), true), Seq, O, 6);
        Assert.Equal(LivenessOutcome.RETRY_REQUIRED, d.Outcome);
        Assert.Equal(expected, d.PrimaryReason);
    }

    [Fact]
    public void Too_few_frames_is_a_retry()
    {
        var d = LivenessPolicy.Decide(R(Good(0.9, 3), true), Seq, O, 3);
        Assert.Equal(LivenessOutcome.RETRY_REQUIRED, d.Outcome);
        Assert.Equal(LivenessReasons.InsufficientFrames, d.PrimaryReason);
    }

    [Fact]
    public void Pad_scores_of_unusable_frames_are_ignored()
    {
        // 3 usable bona fide frames, 3 unusable frames carrying a (meaningless) low score.
        var frames = Good(0.95, 3).Concat(Enumerable.Range(3, 3).Select(i => F(i, 0.01, 1, "BLURRY")));
        Assert.Equal(LivenessOutcome.LIVE_CONFIRMED, LivenessPolicy.Decide(R(frames, true), Seq, O, 6).Outcome);
    }

    [Fact]
    public void Applicant_messages_contain_no_numbers_or_model_details_and_never_claim_identity()
    {
        foreach (var o in Enum.GetValues<LivenessOutcome>())
            foreach (var reason in typeof(LivenessReasons).GetFields().Select(f => (string)f.GetRawConstantValue()!).Append(null))
            {
                var m = LivenessMessages.For(o, reason);
                Assert.False(string.IsNullOrWhiteSpace(m));
                Assert.DoesNotContain(m, c => char.IsDigit(c));
                Assert.DoesNotContain("yunet", m, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("score", m, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("verified your identity", m, StringComparison.OrdinalIgnoreCase);
            }
        Assert.Contains("not been matched", LivenessMessages.For(LivenessOutcome.LIVE_CONFIRMED, null));
    }

    [Fact]
    public void Challenges_are_random_bounded_and_well_formed()
    {
        var seen = new HashSet<string>();
        for (var i = 0; i < 300; i++)
        {
            var s = ChallengeGenerator.Generate(O);
            Assert.InRange(s.Count, O.ChallengeMinSteps, O.ChallengeMaxSteps);
            Assert.All(s, x => Assert.Contains(x, ChallengeSteps.All));
            Assert.NotEqual(ChallengeSteps.Centre, s[0]);
            for (var k = 1; k < s.Count; k++) Assert.NotEqual(s[k - 1], s[k]);
            seen.Add(string.Join(',', s));
        }
        Assert.True(seen.Count >= 6, $"challenges look predictable: only {seen.Count} distinct sequences");
    }

    [Fact]
    public void Options_are_validated_and_liveness_is_disabled_by_default()
    {
        Assert.False(new LivenessOptions().Enabled);
        Assert.False(new BiometricsOptions().AllowMockFaceMatch);
        var v = new LivenessOptionsValidator();
        Assert.True(v.Validate(null, new LivenessOptions()).Succeeded);
        Assert.False(v.Validate(null, new LivenessOptions { PadSpoofThreshold = 0.9, PadBonaFideThreshold = 0.5 }).Succeeded);
        Assert.False(v.Validate(null, new LivenessOptions { MinFrames = 10, MaxFrames = 4 }).Succeeded);
        Assert.False(v.Validate(null, new LivenessOptions { MaxAttempts = 0 }).Succeeded);
    }
}
