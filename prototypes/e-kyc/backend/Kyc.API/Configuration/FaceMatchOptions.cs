using Microsoft.Extensions.Options;

namespace Kyc.API.Configuration;

/// <summary>
/// Phase 4 passport portrait extraction and 1:1 face matching. Disabled by default; while disabled the applicant journey is
/// exactly what it was before. No embedding model is installed or approved, so with this switched on the best possible result is
/// INCONCLUSIVE (manual review): MATCH and NO_MATCH are unreachable (see FaceMatchPolicy).
/// </summary>
public sealed class FaceMatchOptions
{
    public const string Section = "FaceMatch";
    public bool Enabled { get; set; }
    /// <summary>Recorded with every attempt; bump it when rules or thresholds change.</summary>
    public string PolicyVersion { get; set; } = "face-match-policy-1";
    /// <summary>Wall-clock budget for the measurement call.</summary>
    public int AssessmentTimeoutSeconds { get; set; } = 25;
    public int MaxImageBytes { get; set; } = 8 * 1024 * 1024;
    /// <summary>Id of an embedding model that has been reviewed AND approved. Null = none. Setting it alone never enables a decision.</summary>
    public string? ApprovedModelId { get; set; }
    /// <summary>Decision threshold validated on authorised data. Null = NOT calibrated. There is no default and none may be guessed.</summary>
    public double? CalibratedThreshold { get; set; }
    /// <summary>Reference to the threshold evaluation record (docs/biometrics). Required together with CalibratedThreshold.</summary>
    public string? ThresholdEvaluationId { get; set; }
    /// <summary>Document types an owner has approved as usually having no usable portrait. A missing portrait on any other type
    /// sends the case to a person. Empty = no such approval exists.</summary>
    public string[] NoPortraitDocumentTypes { get; set; } = [];
    /// <summary>Immediate extra attempts after a technical failure.</summary>
    public int TechnicalRetries { get; set; } = 1;
}

public sealed class FaceMatchOptionsValidator : IValidateOptions<FaceMatchOptions>
{
    public ValidateOptionsResult Validate(string? name, FaceMatchOptions o)
    {
        var e = new List<string>();
        void Need(bool ok, string m) { if (!ok) e.Add("FaceMatch: " + m); }
        Need(o.AssessmentTimeoutSeconds is >= 2 and <= 120, "AssessmentTimeoutSeconds must be 2-120.");
        Need(o.TechnicalRetries is >= 0 and <= 3, "TechnicalRetries must be 0-3.");
        Need(o.MaxImageBytes is >= 100_000 and <= 16 * 1024 * 1024, "MaxImageBytes must be 100 KB - 16 MB.");
        Need(!string.IsNullOrWhiteSpace(o.PolicyVersion) && o.PolicyVersion.Length <= 32, "PolicyVersion is required (max 32).");
        Need(o.CalibratedThreshold is null || (o.CalibratedThreshold is > 0 and < 1 && !string.IsNullOrWhiteSpace(o.ThresholdEvaluationId)),
            "CalibratedThreshold must be in (0,1) and requires ThresholdEvaluationId.");
        return e.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(e);
    }
}
