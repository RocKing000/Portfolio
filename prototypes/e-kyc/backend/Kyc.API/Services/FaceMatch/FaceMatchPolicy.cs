using Kyc.API.Configuration;
using Kyc.API.DTOs.Processing;

namespace Kyc.API.Services.FaceMatch;

/// <summary>
/// Pure decision functions (no I/O). Python only measures; this decides.
///
/// A comparison can PASS only when all of these hold: the processing service reports a loaded model, it is the model named in
/// <see cref="FaceMatchOptions.ApprovedModelId"/>, a calibrated threshold with an evaluation id is configured, and the model
/// produced a valid number at or above it. No model is approved and no threshold exists, so nothing passes in a real
/// deployment. Nothing here ever rejects anyone: everything that is not a pass goes to a person.
/// </summary>
public static class FaceMatchPolicy
{
    public static PortraitFinding Portrait(FaceMatchAssessResponse r)
    {
        var found = r.Pages.Where(p => p.PortraitFound).OrderBy(p => p.PageIndex).FirstOrDefault();
        if (found is not null)
            return found.Issues.Count > 0
                ? new(PortraitStatus.POOR_QUALITY, FaceMatchReasons.PortraitQualityLow, found.PageIndex)
                : new(PortraitStatus.FOUND, FaceMatchReasons.PortraitFound, found.PageIndex);
        if (r.Pages.Any(p => p.Issues.Contains("MULTIPLE_FACES")))
            return new(PortraitStatus.MULTIPLE_FACES, FaceMatchReasons.MultiplePortraitFaces, null);
        // A face somewhere this document type does not carry one, or a page of the wrong shape: the layout is not one that is
        // understood. It is never used in place of a portrait.
        return r.Pages.Any(p => p.Issues.Contains("PORTRAIT_OUTSIDE_EXPECTED_REGION") || p.Issues.Contains("PAGE_NOT_LANDSCAPE"))
            ? new(PortraitStatus.UNSUPPORTED_LAYOUT, FaceMatchReasons.PortraitLayoutUnsupported, null)
            : new(PortraitStatus.NOT_FOUND, FaceMatchReasons.PortraitNotFound, null);
    }

    public static ComparisonDecision Compare(FaceMatchAssessResponse r, FaceMatchOptions o)
    {
        static ComparisonDecision Open(ComparisonOutcome outcome, string reason) => new(outcome, reason, null);

        var s = r.Selfie;
        if (s is null || s.FaceCount == 0) return Open(ComparisonOutcome.INCONCLUSIVE, FaceMatchReasons.FaceNotFound);
        if (s.FaceCount > 1) return Open(ComparisonOutcome.INCONCLUSIVE, FaceMatchReasons.MultipleSelfieFaces);
        if (s.Issues.Count > 0) return Open(ComparisonOutcome.INCONCLUSIVE, FaceMatchReasons.SelfieQualityLow);

        if (!r.Embedder.Available) return Open(ComparisonOutcome.UNAVAILABLE, FaceMatchReasons.ModelUnavailable);
        if (string.IsNullOrWhiteSpace(o.ApprovedModelId) || !string.Equals(r.Embedder.ModelId, o.ApprovedModelId, StringComparison.Ordinal))
            return Open(ComparisonOutcome.UNAVAILABLE, FaceMatchReasons.ModelNotApproved);
        if (!ThresholdCalibrated(o)) return Open(ComparisonOutcome.UNAVAILABLE, FaceMatchReasons.ThresholdNotCalibrated);
        if (r.Similarity is not { } score || !double.IsFinite(score) || score is < -1 or > 1)
            return Open(ComparisonOutcome.UNAVAILABLE, FaceMatchReasons.ScoreUnavailable);

        return score >= o.CalibratedThreshold!.Value
            ? new(ComparisonOutcome.PASSED, FaceMatchReasons.AtOrAboveThreshold, score)
            : new(ComparisonOutcome.BELOW_THRESHOLD, FaceMatchReasons.BelowThreshold, score);
    }

    /// <summary>
    /// The case-level result. MATCH needs every applicable document to have PASSED, and at least one. A document without a
    /// portrait counts as not applicable only if its type is on the approved list, which is empty by default.
    /// </summary>
    public static FaceMatchOutcome Combine(IReadOnlyList<(ComparisonOutcome Outcome, string Reason)> comparisons)
    {
        var applicable = comparisons.Where(c => c.Outcome != ComparisonOutcome.NOT_APPLICABLE).ToList();
        if (applicable.Count == 0) return FaceMatchOutcome.INCONCLUSIVE;
        if (applicable.All(c => c.Outcome == ComparisonOutcome.PASSED)) return FaceMatchOutcome.MATCH;
        if (applicable.Any(c => c.Outcome == ComparisonOutcome.BELOW_THRESHOLD)) return FaceMatchOutcome.NO_MATCH;
        if (applicable.Any(c => c.Reason is FaceMatchReasons.ServiceUnavailable or FaceMatchReasons.InvalidResponse or FaceMatchReasons.EvidenceUnavailable))
            return FaceMatchOutcome.PROCESSING_ERROR;
        // Nothing was compared because nothing can be (no approved model, threshold or score): that is not "could not decide".
        if (applicable.Any(c => c.Outcome == ComparisonOutcome.UNAVAILABLE)
            && applicable.All(c => c.Outcome is ComparisonOutcome.UNAVAILABLE or ComparisonOutcome.NO_PORTRAIT))
            return FaceMatchOutcome.UNAVAILABLE;
        if (applicable.All(c => c.Outcome is ComparisonOutcome.NO_PORTRAIT or ComparisonOutcome.PASSED)) return FaceMatchOutcome.PORTRAIT_NOT_FOUND;
        return FaceMatchOutcome.INCONCLUSIVE;
    }

    public static bool ThresholdCalibrated(FaceMatchOptions o) => o.CalibratedThreshold is not null && !string.IsNullOrWhiteSpace(o.ThresholdEvaluationId);
}
