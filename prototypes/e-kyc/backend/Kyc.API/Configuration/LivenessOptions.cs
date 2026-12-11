using Microsoft.Extensions.Options;

namespace Kyc.API.Configuration;

/// <summary>
/// Phase 3 hybrid face liveness. Disabled by default; while disabled the applicant journey is exactly what it was before.
/// Liveness is not identity verification: no face is matched to the passport portrait in this phase.
/// </summary>
public sealed class LivenessOptions
{
    public const string Section = "Liveness";
    public bool Enabled { get; set; }
    /// <summary>Policy version recorded with every attempt; bump it when thresholds or rules change.</summary>
    public string PolicyVersion { get; set; } = "liveness-policy-1";
    /// <summary>Attempts (issued challenges) allowed per session before the session goes to manual review.</summary>
    public int MaxAttempts { get; set; } = 3;
    public int ChallengeSeconds { get; set; } = 30;
    public int ChallengeMinSteps { get; set; } = 2;
    public int ChallengeMaxSteps { get; set; } = 3;
    public int MinFrames { get; set; } = 4;
    public int MaxFrames { get; set; } = 8;
    public int MaxFrameBytes { get; set; } = 1024 * 1024;
    /// <summary>Wall-clock budget for the measurement call; the applicant never waits longer than this.</summary>
    public int AssessmentTimeoutSeconds { get; set; } = 20;
    /// <summary>Median PAD score (bona fide) at or above this is required for LIVE_CONFIRMED. Unused while no PAD model exists.</summary>
    public double PadBonaFideThreshold { get; set; } = 0.80;
    /// <summary>Median PAD score at or below this on at least two usable frames is SPOOF_SUSPECTED (manual review, never rejection).</summary>
    public double PadSpoofThreshold { get; set; } = 0.20;
    /// <summary>Minimum share of frames that must be usable (one face, no quality issue).</summary>
    public double MinUsableFrameRatio { get; set; } = 0.5;

    // automated (streamed) challenge with automatic capture. Defaults are untuned: not evaluated on real faces.
    /// <summary>Adds blink to the challenge. It rests on an image heuristic that has NOT been validated on real faces.</summary>
    public bool BlinkExperimental { get; set; }
    /// <summary>Version of the PAD minimum (PadBonaFideThreshold), recorded with every attempt.</summary>
    public string PadThresholdVersion { get; set; } = "pad-minimum-unvalidated-1";
    /// <summary>Time allowed for each instruction before the attempt fails.</summary>
    public int StreamStepSeconds { get; set; } = 12;
    public int StreamTotalSeconds { get; set; } = 75;
    public int StreamMaxFrames { get; set; } = 600;
    /// <summary>Consecutive usable frames an action or the centre position must be held.</summary>
    public int StreamHoldFrames { get; set; } = 2;
    public int CaptureStableFrames { get; set; } = 3;
    /// <summary>Largest movement of the face centre (share of the picture) between frames that still counts as holding still.</summary>
    public double CaptureMaxShift { get; set; } = 0.03;
    public int FaceLostResetMilliseconds { get; set; } = 1500;
    public double BlinkClosedRatio { get; set; } = 0.55;
    public double BlinkOpenRatio { get; set; } = 0.80;
    public int BlinkMinClosedFrames { get; set; } = 2;
}

public sealed class LivenessOptionsValidator : IValidateOptions<LivenessOptions>
{
    public ValidateOptionsResult Validate(string? name, LivenessOptions o)
    {
        var e = new List<string>();
        void Need(bool ok, string m) { if (!ok) e.Add("Liveness: " + m); }
        Need(o.MaxAttempts is >= 1 and <= 10, "MaxAttempts must be 1-10.");
        Need(o.ChallengeSeconds is >= 10 and <= 120, "ChallengeSeconds must be 10-120.");
        Need(o.ChallengeMinSteps >= 1 && o.ChallengeMaxSteps >= o.ChallengeMinSteps && o.ChallengeMaxSteps <= 4, "Challenge steps must satisfy 1 <= min <= max <= 4.");
        Need(o.MinFrames >= 2 && o.MaxFrames >= o.MinFrames && o.MaxFrames <= 16, "Frames must satisfy 2 <= MinFrames <= MaxFrames <= 16.");
        Need(o.MaxFrameBytes is >= 50_000 and <= 4 * 1024 * 1024, "MaxFrameBytes must be 50 KB - 4 MB.");
        Need(o.AssessmentTimeoutSeconds is >= 2 and <= 120, "AssessmentTimeoutSeconds must be 2-120.");
        Need(o.PadSpoofThreshold >= 0 && o.PadSpoofThreshold < o.PadBonaFideThreshold && o.PadBonaFideThreshold <= 1, "PAD thresholds must satisfy 0 <= spoof < bona fide <= 1.");
        Need(o.MinUsableFrameRatio is > 0 and <= 1, "MinUsableFrameRatio must be in (0, 1].");
        Need(o.StreamStepSeconds is >= 3 and <= 60 && o.StreamTotalSeconds >= o.StreamStepSeconds && o.StreamTotalSeconds <= 240,
            "StreamStepSeconds must be 3-60 and StreamTotalSeconds between it and 240.");
        Need(o.StreamMaxFrames is >= 20 and <= 3000, "StreamMaxFrames must be 20-3000.");
        Need(o.StreamHoldFrames is >= 2 and <= 20 && o.CaptureStableFrames is >= 2 and <= 20 && o.BlinkMinClosedFrames is >= 2 and <= 10,
            "Hold, capture and blink frame counts must be at least 2.");
        Need(o.CaptureMaxShift is > 0 and <= 0.2, "CaptureMaxShift must be in (0, 0.2].");
        Need(o.FaceLostResetMilliseconds is >= 200 and <= 10000, "FaceLostResetMilliseconds must be 200-10000.");
        Need(o.BlinkClosedRatio > 0 && o.BlinkClosedRatio < o.BlinkOpenRatio && o.BlinkOpenRatio <= 1, "Blink ratios must satisfy 0 < closed < open <= 1.");
        Need(!string.IsNullOrWhiteSpace(o.PolicyVersion) && o.PolicyVersion.Length <= 32, "PolicyVersion is required (max 32).");
        return e.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(e);
    }
}

/// <summary>Biometric station behaviour. The seeded face match is a mock and is not identity verification.</summary>
public sealed class BiometricsOptions
{
    public const string Section = "Biometrics";
    /// <summary>When false (the default) the simulated selfie-vs-document face match never runs, even if a workflow enables it.
    /// Tests that exercise the mock switch it on explicitly.</summary>
    public bool AllowMockFaceMatch { get; set; }
}
