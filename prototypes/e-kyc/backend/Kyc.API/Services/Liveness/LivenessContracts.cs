using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kyc.API.Services.Liveness;

/// <summary>
/// Versioned outcome contract (liveness-outcome/1.0). LIVE_CONFIRMED means the configured policy was satisfied under the
/// tested conditions. It is NOT identity verification, not proof against deepfakes or virtual cameras, and says nothing
/// about whether the face belongs to the passport holder.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LivenessOutcome>))]
public enum LivenessOutcome { LIVE_CONFIRMED, RETRY_REQUIRED, INCONCLUSIVE, SPOOF_SUSPECTED }

public static class LivenessReasons
{
    public const string NoFace = "NO_FACE", MultipleFaces = "MULTIPLE_FACES", FaceTooSmall = "FACE_TOO_SMALL", FaceTooLarge = "FACE_TOO_LARGE",
        OffCentre = "OFF_CENTRE", PoorLight = "POOR_LIGHT", Glare = "GLARE", Blurry = "BLURRY", HeadTilted = "HEAD_TILTED",
        InsufficientFrames = "INSUFFICIENT_FRAMES", InsufficientUsableFrames = "INSUFFICIENT_USABLE_FRAMES",
        ChallengeNotObserved = "CHALLENGE_NOT_OBSERVED", ChallengeExpired = "CHALLENGE_EXPIRED", ChallengeCompleted = "CHALLENGE_COMPLETED",
        PadUnavailable = "PAD_UNAVAILABLE", PadBonaFide = "PAD_BONA_FIDE", PadScoreLow = "PAD_SCORE_LOW", PadScoreBorderline = "PAD_SCORE_BORDERLINE",
        ServiceUnavailable = "SERVICE_UNAVAILABLE", AttemptsExhausted = "ATTEMPTS_EXHAUSTED",
        StepTimeout = "STEP_TIMEOUT", FrameLimit = "FRAME_LIMIT", AssistedReview = "ASSISTED_REVIEW_REQUESTED";
}

/// <summary>Fixed, safe applicant-facing text per outcome and primary reason. Never includes scores or model details.</summary>
public static class LivenessMessages
{
    public static string For(LivenessOutcome outcome, string? primaryReason) => (outcome, primaryReason) switch
    {
        (LivenessOutcome.LIVE_CONFIRMED, _) => "Liveness confirmed for this check. Your face has not been matched to your passport photo.",
        (LivenessOutcome.RETRY_REQUIRED, LivenessReasons.AttemptsExhausted) => "There are no automated attempts left. Ask a person to complete this step.",
        (_, LivenessReasons.AttemptsExhausted) => "We could not confirm liveness automatically. A reviewer will look at this session.",
        (_, LivenessReasons.NoFace) => "We could not see a face. Centre your face in the frame and try again.",
        (_, LivenessReasons.MultipleFaces) => "More than one face was visible. Make sure only you are in the frame.",
        (_, LivenessReasons.FaceTooSmall) => "Move a little closer to the camera and try again.",
        (_, LivenessReasons.FaceTooLarge) => "Move a little further from the camera and try again.",
        (_, LivenessReasons.OffCentre) => "Keep your face in the centre of the frame and try again.",
        (_, LivenessReasons.PoorLight) => "The lighting was not suitable. Face a light source and try again.",
        (_, LivenessReasons.Glare) => "There was glare on your face. Avoid direct reflections and try again.",
        (_, LivenessReasons.Blurry) => "The picture was not sharp enough. Hold still and try again.",
        (_, LivenessReasons.HeadTilted) => "Keep your head level and try again.",
        (_, LivenessReasons.ChallengeNotObserved) => "We did not see the requested head movements. Follow the instructions and try again.",
        (_, LivenessReasons.ChallengeExpired) => "The time for this check ran out. Please start the check again.",
        (_, LivenessReasons.InsufficientFrames or LivenessReasons.InsufficientUsableFrames) => "The capture was too short or unclear. Please try again.",
        (_, LivenessReasons.ServiceUnavailable) => "The check could not be completed right now. Please try again shortly.",
        (_, LivenessReasons.StepTimeout or LivenessReasons.FrameLimit) => "We did not see the requested action in time. You can try again or ask for a manual check.",
        (_, LivenessReasons.AssistedReview) => "Your photo has been sent to a reviewer, who will complete the check.",
        (LivenessOutcome.SPOOF_SUSPECTED, _) => "We could not confirm a live capture. A reviewer will look at this session.",
        (LivenessOutcome.INCONCLUSIVE, LivenessReasons.PadUnavailable) => "Liveness could not be confirmed with the checks available. A reviewer will look at this session.",
        (LivenessOutcome.INCONCLUSIVE, _) => "We could not confirm liveness. Please try again, or a reviewer will look at this session.",
        _ => "Please try again.",
    };
}

public sealed record LivenessDecision(LivenessOutcome Outcome, IReadOnlyList<string> Reasons, bool ChallengeCompleted, LivenessConfidence Confidence)
{
    public string? PrimaryReason => Reasons.Count > 0 ? Reasons[0] : null;
    public string ReasonsJson => JsonSerializer.Serialize(Reasons);
}

/// <summary>Numbers recorded for operators. Kept separate from the decision: a high number never decides anything on its own.</summary>
public sealed record LivenessConfidence(int Frames, int UsableFrames, double? PadMedian, double? PadMin, double? MedianFaceScore);
