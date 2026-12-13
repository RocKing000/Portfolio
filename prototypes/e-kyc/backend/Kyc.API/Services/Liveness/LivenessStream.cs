using System.Security.Cryptography;
using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;

namespace Kyc.API.Services.Liveness;

/// <summary>
/// The automated challenge: the applicant follows one instruction at a time while frames arrive one by one, and the server
/// decides every transition and when to take the selfie. This is an ACTIVE CHALLENGE, not presentation-attack detection:
/// a random order does not stop a replayed, injected or synthetic video that performs the actions.
/// </summary>
public static class StreamActions
{
    public const string Blink = "BLINK", TurnLeft = "TURN_LEFT", TurnRight = "TURN_RIGHT";

    /// <summary>Every enabled action once, in a cryptographically random order that differs from the previous one.</summary>
    public static List<string> Generate(bool blink, IReadOnlyList<string>? previous)
    {
        string[] actions = blink ? [Blink, TurnLeft, TurnRight] : [TurnLeft, TurnRight];
        string[] order;
        do
        {
            order = [.. actions];
            RandomNumberGenerator.Shuffle(order.AsSpan());
        } while (previous is not null && order.SequenceEqual(previous));
        return [.. order];
    }
}

/// <summary>Codes the applicant interface can show. Distinct from the attempt outcome and from PAD.</summary>
public static class StreamStates
{
    public const string FaceNotDetected = "FACE_NOT_DETECTED", FacePositionInvalid = "FACE_POSITION_INVALID",
        ImageQualityInsufficient = "IMAGE_QUALITY_INSUFFICIENT", ChallengePending = "CHALLENGE_PENDING",
        ChallengePassed = "CHALLENGE_PASSED", ChallengeFailed = "CHALLENGE_FAILED", CaptureReady = "CAPTURE_READY",
        Captured = "CAPTURED", Inconclusive = "LIVENESS_INCONCLUSIVE";
}

public static class PadStates
{
    public const string Confirmed = "PAD_CONFIRMED", NotConfirmed = "PAD_NOT_CONFIRMED", Unavailable = "PAD_UNAVAILABLE";
}

public enum StreamPhase { NEUTRAL, ACTION, RETURN, CAPTURE }

public sealed record ObservedAction(string Action, int AtMs);

/// <summary>Progress of one attempt, stored as JSON on the attempt row: counters and codes only, never images or landmarks.</summary>
public sealed class StreamProgress
{
    public List<string> Actions { get; set; } = [];
    public int Index { get; set; }
    public StreamPhase Phase { get; set; }
    public int Run { get; set; }
    public int ClosedRun { get; set; }
    public bool EyesWereOpen { get; set; }
    public List<double> OpenSamples { get; set; } = [];
    public int LastSequence { get; set; }
    public string? LastHash { get; set; }
    public int Frames { get; set; }
    public int UsableFrames { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset StepStartedAt { get; set; }
    public DateTimeOffset? LastFrameAt { get; set; }
    public DateTimeOffset? FaceLostAt { get; set; }
    public int Stable { get; set; }
    public double LastX { get; set; }
    public double LastY { get; set; }
    public double BestSharpness { get; set; }
    public List<double> PadScores { get; set; } = [];
    public List<ObservedAction> Observed { get; set; } = [];
    public int Resets { get; set; }

    public bool ActionsComplete => Index >= Actions.Count;
    public string? CurrentAction => Index < Actions.Count ? Actions[Index] : null;
}

public sealed record StreamStep(string State, string? Hint, bool Capture = false, string? Failure = null);

/// <summary>Pure transition function: one measured frame in, new progress and what to tell the applicant out.</summary>
public static class LivenessStreamMachine
{
    private const double Centre = 0.12, Turn = 0.22;
    private const int NeutralOpenSamples = 2, MaxOpenSamples = 10, MaxPadScores = 20, MaxClosedRun = 40;

    public static StreamStep Advance(StreamProgress p, LivenessFrameObservation f, bool blinkEnabled, DateTimeOffset now, LivenessOptions o)
    {
        if (now - p.StepStartedAt > TimeSpan.FromSeconds(o.StreamStepSeconds))
            return new(StreamStates.ChallengeFailed, null, Failure: LivenessReasons.StepTimeout);

        // A pause in the stream (camera interrupted, page hidden): whoever is there now starts the actions again.
        var lostAfter = TimeSpan.FromMilliseconds(o.FaceLostResetMilliseconds);
        if (p.LastFrameAt is { } last && now - last > lostAfter + lostAfter) Reset(p, now);
        p.LastFrameAt = now;
        p.Frames++;

        if (f.FaceCount != 1)
        {
            ClearRuns(p);
            p.FaceLostAt ??= now;
            // A second person, or the face gone for longer than a moment, voids what was observed.
            if (f.FaceCount > 1 || now - p.FaceLostAt >= lostAfter) Reset(p, now);
            return f.FaceCount > 1
                ? new(StreamStates.FacePositionInvalid, LivenessReasons.MultipleFaces)
                : new(StreamStates.FaceNotDetected, LivenessReasons.NoFace);
        }
        p.FaceLostAt = null;

        var position = f.Issues.FirstOrDefault(i => i is LivenessReasons.FaceTooSmall or LivenessReasons.FaceTooLarge
            or LivenessReasons.OffCentre or LivenessReasons.HeadTilted);
        if (position is not null)
        {
            ClearRuns(p);
            return new(StreamStates.FacePositionInvalid, position);
        }
        if (f.Issues.Count > 0 || f.YawIndex is not { } yaw)
        {
            ClearRuns(p);
            return new(StreamStates.ImageQualityInsufficient, f.Issues.FirstOrDefault());
        }

        p.UsableFrames++;
        // The latest scores, so that the frame kept as the selfie is always among those judged.
        if (f.PadScore is { } pad)
        {
            p.PadScores.Add(pad);
            if (p.PadScores.Count > MaxPadScores) p.PadScores.RemoveAt(0);
        }
        var centred = Math.Abs(yaw) <= Centre;

        switch (p.Phase)
        {
            case StreamPhase.NEUTRAL:
                Sample(p, f, centred);
                p.Run = centred ? p.Run + 1 : 0;
                // With blink in play, wait for an open-eye reference too; if the eyes cannot be measured the step times out.
                if (p.Run >= o.StreamHoldFrames && (!blinkEnabled || p.OpenSamples.Count >= NeutralOpenSamples)) Next(p, StreamPhase.ACTION, now);
                return new(StreamStates.ChallengePending, blinkEnabled && centred && f.EyeOpenness is null ? "EYES_NOT_CLEAR" : null);

            case StreamPhase.ACTION when p.CurrentAction == StreamActions.Blink:
                return Blink(p, f, centred, now, o);

            case StreamPhase.ACTION:
                var left = p.CurrentAction == StreamActions.TurnLeft;
                var turned = left ? yaw >= Turn : yaw <= -Turn;
                p.Run = turned ? p.Run + 1 : 0;
                if (p.Run >= o.StreamHoldFrames) Next(p, StreamPhase.RETURN, now);
                return new(StreamStates.ChallengePending, (left ? yaw <= -Turn : yaw >= Turn) ? "OTHER_WAY" : null);

            case StreamPhase.RETURN:
                Sample(p, f, centred);
                p.Run = centred ? p.Run + 1 : 0;
                if (p.Run >= o.StreamHoldFrames) Complete(p, now);
                return new(StreamStates.ChallengePending, null);

            default:
                return Capture(p, f, centred, o);
        }
    }

    private static StreamStep Blink(StreamProgress p, LivenessFrameObservation f, bool centred, DateTimeOffset now, LivenessOptions o)
    {
        if (!centred || f.EyeOpenness is not { } value)
        {
            p.ClosedRun = 0; // uncertain frames are never counted as closed eyes
            return new(StreamStates.ChallengePending, centred ? "EYES_NOT_CLEAR" : null);
        }
        var baseline = Median(p.OpenSamples);
        if (baseline <= 0)
        {
            Sample(p, f, centred);
            return new(StreamStates.ChallengePending, null);
        }
        if (value <= o.BlinkClosedRatio * baseline)
        {
            if (p.EyesWereOpen) p.ClosedRun++;
            if (p.ClosedRun > MaxClosedRun) { p.ClosedRun = 0; p.EyesWereOpen = false; }
        }
        else if (value >= o.BlinkOpenRatio * baseline)
        {
            if (p.ClosedRun >= o.BlinkMinClosedFrames) Complete(p, now);
            p.ClosedRun = 0;
            p.EyesWereOpen = true;
        }
        else if (p.ClosedRun < o.BlinkMinClosedFrames) p.ClosedRun = 0; // half open: a single closed frame is not a blink
        return new(StreamStates.ChallengePending, null);
    }

    private static StreamStep Capture(StreamProgress p, LivenessFrameObservation f, bool centred, LivenessOptions o)
    {
        var baseline = Median(p.OpenSamples);
        var eyesShut = f.EyeOpenness is { } e && baseline > 0 && e < o.BlinkOpenRatio * baseline;
        double x = f.CentreOffsetX ?? 0, y = f.CentreOffsetY ?? 0;
        var still = Math.Abs(x - p.LastX) <= o.CaptureMaxShift && Math.Abs(y - p.LastY) <= o.CaptureMaxShift;
        p.LastX = x;
        p.LastY = y;
        p.Stable = !centred || eyesShut ? 0 : still ? p.Stable + 1 : 1;
        if (p.Stable == 0) return new(StreamStates.ChallengePassed, "HOLD_STILL");

        var sharpness = f.Sharpness ?? 0;
        p.BestSharpness = Math.Max(p.BestSharpness, sharpness);
        // Take a sharp frame of the still window rather than the first one after the last action.
        var capture = p.Stable >= o.CaptureStableFrames
            && (sharpness >= 0.85 * p.BestSharpness || p.Stable >= 2 * o.CaptureStableFrames);
        return new(StreamStates.CaptureReady, "HOLD_STILL", capture);
    }

    private static void Sample(StreamProgress p, LivenessFrameObservation f, bool centred)
    {
        if (!centred || f.EyeOpenness is not { } e || e <= 0) return;
        var baseline = Median(p.OpenSamples);
        if (baseline > 0 && e < 0.8 * baseline) return; // do not learn "open" from closing eyes
        p.OpenSamples.Add(e);
        if (p.OpenSamples.Count > MaxOpenSamples) p.OpenSamples.RemoveAt(0);
    }

    private static void Complete(StreamProgress p, DateTimeOffset now)
    {
        p.Observed.Add(new(p.CurrentAction!, (int)(now - p.StartedAt).TotalMilliseconds));
        p.Index++;
        Next(p, p.ActionsComplete ? StreamPhase.CAPTURE : StreamPhase.ACTION, now);
    }

    private static void Next(StreamProgress p, StreamPhase phase, DateTimeOffset now)
    {
        p.Phase = phase;
        p.StepStartedAt = now;
        ClearRuns(p);
        p.EyesWereOpen = false;
    }

    private static void ClearRuns(StreamProgress p)
    {
        p.Run = 0;
        p.ClosedRun = 0;
        p.Stable = 0;
    }

    private static void Reset(StreamProgress p, DateTimeOffset now)
    {
        if (p.Phase == StreamPhase.NEUTRAL && p.Index == 0) return; // nothing observed yet
        p.Index = 0;
        p.Observed.Clear();
        p.OpenSamples.Clear();
        p.PadScores.Clear();
        p.BestSharpness = 0;
        p.Resets++;
        Next(p, StreamPhase.NEUTRAL, now);
    }

    public static string Instruction(StreamProgress p) => p.Phase switch
    {
        StreamPhase.NEUTRAL => "Look directly at the camera.",
        StreamPhase.RETURN => "Return to the centre.",
        StreamPhase.CAPTURE => "Hold still. Capturing your selfie.",
        _ => p.CurrentAction switch
        {
            StreamActions.Blink => "Blink once: close your eyes for a moment, then open them.",
            StreamActions.TurnLeft => "Slowly turn your head left.",
            _ => "Slowly turn your head right.",
        },
    };

    public static string? HintText(string? hint) => hint switch
    {
        null => null,
        LivenessReasons.NoFace => "Position your face inside the frame.",
        LivenessReasons.MultipleFaces => "Make sure only you are in the frame.",
        LivenessReasons.FaceTooSmall => "Move a little closer.",
        LivenessReasons.FaceTooLarge => "Move a little further away.",
        LivenessReasons.OffCentre => "Position your face inside the frame.",
        LivenessReasons.HeadTilted => "Keep your head level.",
        LivenessReasons.PoorLight => "Face a light source.",
        LivenessReasons.Glare => "Avoid reflections on your face.",
        LivenessReasons.Blurry => "Hold still so the picture is sharp.",
        "EYES_NOT_CLEAR" => "Keep your eyes clearly visible.",
        "OTHER_WAY" => "The other way.",
        "HOLD_STILL" => "Hold still.",
        "SERVICE_BUSY" => "One moment…",
        _ => null,
    };

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        var s = values.OrderBy(v => v).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }
}
