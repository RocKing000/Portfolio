using System.Text.Json;
using System.Text.Json.Serialization;
using Kyc.API.DTOs.Processing;

namespace Kyc.API.Services.FaceMatch;

/// <summary>
/// Versioned outcome contract (face-match-outcome/1.0). It is separate from liveness: a live face is not the passport holder,
/// and a face match says nothing about liveness or passport authenticity. MATCH / NO_MATCH are unreachable in this build
/// (no approved model, no calibrated threshold) - see <see cref="FaceMatchPolicy"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<FaceMatchOutcome>))]
public enum FaceMatchOutcome { MATCH, NO_MATCH, INCONCLUSIVE, PORTRAIT_NOT_FOUND, FACE_NOT_FOUND, MULTIPLE_FACES, PROCESSING_ERROR, UNAVAILABLE }

/// <summary>Missing, ambiguous, poor quality, unsupported layout, unreadable input and processing failure are kept apart.</summary>
public enum PortraitStatus { FOUND, NOT_FOUND, MULTIPLE_FACES, POOR_QUALITY, UNSUPPORTED_LAYOUT, UNREADABLE, FAILED }

public enum ComparisonOutcome { PASSED, BELOW_THRESHOLD, INCONCLUSIVE, UNAVAILABLE, NO_PORTRAIT, NOT_APPLICABLE }

public static class FaceMatchReasons
{
    public const string ModelUnavailable = "MODEL_UNAVAILABLE", ModelNotApproved = "MODEL_NOT_APPROVED",
        ThresholdNotCalibrated = "THRESHOLD_NOT_CALIBRATED", ScoreUnavailable = "SCORE_UNAVAILABLE",
        AtOrAboveThreshold = "AT_OR_ABOVE_THRESHOLD", BelowThreshold = "BELOW_THRESHOLD",
        PortraitFound = "PORTRAIT_FOUND", PortraitNotFound = "PORTRAIT_NOT_FOUND", PortraitQualityLow = "PORTRAIT_QUALITY_LOW",
        MultiplePortraitFaces = "MULTIPLE_PORTRAIT_FACES", SelfieQualityLow = "SELFIE_QUALITY_LOW", FaceNotFound = "FACE_NOT_FOUND",
        MultipleSelfieFaces = "MULTIPLE_SELFIE_FACES", ImageUnreadable = "IMAGE_UNREADABLE", EvidenceUnavailable = "EVIDENCE_UNAVAILABLE",
        ServiceUnavailable = "SERVICE_UNAVAILABLE", InvalidResponse = "INVALID_RESPONSE", NoDocument = "NO_DOCUMENT",
        PortraitLayoutUnsupported = "PORTRAIT_LAYOUT_UNSUPPORTED";
}

/// <summary>Fixed, safe applicant-facing text. Never includes a score, a percentage, a threshold or a model name.</summary>
public static class FaceMatchMessages
{
    public static string For(FaceMatchOutcome outcome) => outcome == FaceMatchOutcome.MATCH
        ? "Your selfie matched the photographs on your documents under the configured policy."
        : "Your selfie could not be compared with your document photographs automatically. A reviewer will look at it.";
}

public sealed record PortraitFinding(PortraitStatus Status, string Reason, int? PageIndex);
public sealed record ComparisonDecision(ComparisonOutcome Outcome, string Reason, double? Score);

/// <summary>Stored in VerificationResults.ResultJson for the face-match check: decision metadata only (no score, crop, landmark or embedding).</summary>
public sealed record FaceMatchOutcomeRecord : ProcessingResponse
{
    public string Outcome { get; init; } = "";
    public List<string> ReasonCodes { get; init; } = [];
    public string? RecaptureTarget { get; init; }
    public string PolicyVersion { get; init; } = "";
    public string ContractVersion { get; init; } = FaceMatchService.ContractVersion;
    /// <summary>True only for MATCH, which is unreachable in this build.</summary>
    public bool IdentityMatched { get; init; }
    public bool ModelAvailable { get; init; }
    public bool ThresholdCalibrated { get; init; }
}

public static class FaceMatchDtoExtensions
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Adds the outcome code and reason codes of a Phase 4 face-match check to its DTO. Legacy (mock) rows are returned unchanged.</summary>
    public static Kyc.API.DTOs.CheckResultDto WithFaceMatchOutcome(this Kyc.API.DTOs.CheckResultDto dto, Kyc.API.Entities.VerificationResult r)
    {
        if (r.CheckType != Kyc.API.Models.CheckType.FACE_MATCH || r.ResultJson is null) return dto;
        try
        {
            var rec = JsonSerializer.Deserialize<FaceMatchOutcomeRecord>(r.ResultJson, Web);
            if (rec is null || !rec.ContractVersion.StartsWith("face-match-outcome/", StringComparison.Ordinal) || rec.Outcome.Length == 0) return dto;
            return dto with { OutcomeCode = rec.Outcome, ReasonCodes = rec.ReasonCodes, RecaptureTarget = rec.RecaptureTarget, ContractVersion = rec.ContractVersion };
        }
        catch (JsonException) { return dto; }
    }
}
