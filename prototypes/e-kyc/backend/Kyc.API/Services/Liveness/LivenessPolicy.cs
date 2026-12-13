using System.Security.Cryptography;
using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;

namespace Kyc.API.Services.Liveness;

public static class ChallengeSteps
{
    public const string Left = "TURN_LEFT", Right = "TURN_RIGHT", Centre = "CENTRE";
    public static readonly string[] All = [Left, Right, Centre];
    public static string Instruction(string step) => step switch
    {
        Left => "Turn your head slowly to your left",
        Right => "Turn your head slowly to your right",
        _ => "Look straight at the camera",
    };
}

/// <summary>Server-side randomised challenge: 2-3 steps from turn-left / turn-right / centre, cryptographically random,
/// first step is always a turn, no step repeated back to back. Blink is intentionally not offered (detector has no eyelid signal).</summary>
public static class ChallengeGenerator
{
    public static List<string> Generate(LivenessOptions o)
    {
        var n = RandomNumberGenerator.GetInt32(o.ChallengeMinSteps, o.ChallengeMaxSteps + 1);
        var seq = new List<string>();
        for (var i = 0; i < n; i++)
        {
            string[] pool = ChallengeSteps.All
                .Where(s => (i > 0 || s != ChallengeSteps.Centre) && (seq.Count == 0 || seq[^1] != s))
                .ToArray();
            seq.Add(pool[RandomNumberGenerator.GetInt32(pool.Length)]);
        }
        return seq;
    }
}

/// <summary>
/// Pure decision function. Python supplies measurements; this is where they become an outcome. Rules, in order:
/// 1. too few frames / a second face / too few usable frames / quality problems -> RETRY_REQUIRED (nobody is accused);
/// 2. challenge not seen in order -> RETRY_REQUIRED;
/// 3. no verified PAD model -> INCONCLUSIVE/PAD_UNAVAILABLE. A face, good quality and a completed challenge are NOT PAD,
///    so LIVE_CONFIRMED is unreachable without one;
/// 4. PAD clearly low -> SPOOF_SUSPECTED (manual review, never an automatic fraud finding); borderline -> INCONCLUSIVE;
/// 5. otherwise LIVE_CONFIRMED. A completed challenge can never override a PAD result.
/// </summary>
public static class LivenessPolicy
{
    private static readonly string[] IssuePriority =
    [
        LivenessReasons.MultipleFaces, LivenessReasons.NoFace, LivenessReasons.FaceTooSmall, LivenessReasons.FaceTooLarge,
        LivenessReasons.OffCentre, LivenessReasons.PoorLight, LivenessReasons.Glare, LivenessReasons.Blurry, LivenessReasons.HeadTilted,
    ];

    public static LivenessDecision Decide(LivenessAssessResponse r, IReadOnlyList<string> expected, LivenessOptions o, int submittedFrames)
    {
        var frames = r.Frames;
        var usable = frames.Where(f => f.FaceCount == 1 && f.Issues.Count == 0).ToList();
        var padScores = usable.Where(f => f.PadScore.HasValue).Select(f => f.PadScore!.Value).OrderBy(x => x).ToList();
        double? padMedian = padScores.Count == 0 ? null : Median(padScores);
        var conf = new LivenessConfidence(frames.Count, usable.Count, padMedian, padScores.Count == 0 ? null : padScores[0],
            Median(frames.Where(f => f.DetectorScore.HasValue).Select(f => f.DetectorScore!.Value).OrderBy(x => x).ToList()));

        LivenessDecision Retry(params string[] reasons) => new(LivenessOutcome.RETRY_REQUIRED, reasons, false, conf);

        if (submittedFrames < o.MinFrames || frames.Count < o.MinFrames) return Retry(LivenessReasons.InsufficientFrames);
        // A second person in any frame voids the capture, as it does in the automated check.
        if (frames.Any(f => f.FaceCount > 1)) return Retry(LivenessReasons.MultipleFaces);

        if (usable.Count < Math.Max(2, (int)Math.Ceiling(frames.Count * o.MinUsableFrameRatio)))
        {
            // Name the most common problem so the applicant gets one actionable instruction.
            var main = frames.SelectMany(f => f.Issues).GroupBy(i => i)
                .OrderByDescending(g => g.Count()).ThenBy(g => Array.IndexOf(IssuePriority, g.Key) is var ix && ix < 0 ? 99 : ix)
                .Select(g => g.Key).FirstOrDefault();
            return Retry(main ?? LivenessReasons.InsufficientUsableFrames);
        }

        var challengeDone = expected.Count > 0 && r.ChallengeSteps.Count == expected.Count
            && r.ChallengeSteps.Select(s => s.Step).SequenceEqual(expected) && r.ChallengeSteps.All(s => s.Observed);
        if (expected.Count > 0 && !challengeDone) return Retry(LivenessReasons.ChallengeNotObserved);

        return ApplyPad(r.Pad.Available, padScores, o, challengeDone, conf);
    }

    /// <summary>
    /// The PAD rules, shared by the batch and the automated challenge. Without a verified PAD model nothing can be confirmed,
    /// however well the actions were performed. <paramref name="padScores"/> must be sorted.
    /// </summary>
    public static LivenessDecision ApplyPad(bool padAvailable, IReadOnlyList<double> padScores, LivenessOptions o, bool challengeDone,
        LivenessConfidence conf)
    {
        var reasons = new List<string>();
        if (challengeDone) reasons.Add(LivenessReasons.ChallengeCompleted);

        if (!padAvailable || padScores.Count == 0)
            return new(LivenessOutcome.INCONCLUSIVE, [LivenessReasons.PadUnavailable, .. reasons], challengeDone, conf);

        var padMedian = Median([.. padScores]);
        if (padScores.Count(s => s <= o.PadSpoofThreshold) >= 2 && padMedian <= o.PadSpoofThreshold)
            return new(LivenessOutcome.SPOOF_SUSPECTED, [LivenessReasons.PadScoreLow, .. reasons], challengeDone, conf);

        if (padMedian < o.PadBonaFideThreshold)
            return new(LivenessOutcome.INCONCLUSIVE, [LivenessReasons.PadScoreBorderline, .. reasons], challengeDone, conf);

        return new(LivenessOutcome.LIVE_CONFIRMED, [LivenessReasons.PadBonaFide, .. reasons], challengeDone, conf);
    }

    private static double Median(List<double> sorted) =>
        sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
}
