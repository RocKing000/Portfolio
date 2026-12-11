using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services;

/// <summary>
/// What staff are shown, and what a decision records, about the biometric checks. The three stay separate: PAD as achieved
/// score and minimum only; face matching per document as an outcome and reason, with no score (display policy not yet approved).
/// </summary>
public static class BiometricReview
{
    public static async Task<BiometricReviewDto?> ViewAsync(KycDbContext db, Guid sessionId, CancellationToken ct)
    {
        var attempt = await LatestAttemptAsync(db, sessionId, ct);
        var comparisons = await ComparisonsAsync(db, sessionId, ct);
        if (attempt is null && comparisons.Count == 0) return null;
        var portraitIds = comparisons.Where(c => c.PortraitId != null).Select(c => c.PortraitId!.Value).ToList();
        var portraits = await db.DocumentPortraits.AsNoTracking().Where(p => portraitIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Status, ct);
        return new(
            attempt?.PadMinimum is { } minimum ? new PadScoreDto(attempt.PadScore, minimum) : null,
            comparisons.Select(c => new DocumentFaceDto(c.DocumentKey, c.DocumentType,
                c.PortraitId is { } id && portraits.TryGetValue(id, out var status) ? status : null, c.Outcome, c.ReasonCode)).ToList());
    }

    /// <summary>The provenance retained with a final human decision. No face scores, images or hashes.</summary>
    public static async Task<object?> DecisionRecordAsync(KycDbContext db, Guid sessionId, string decision, CancellationToken ct)
    {
        var attempt = await LatestAttemptAsync(db, sessionId, ct);
        var comparisons = await ComparisonsAsync(db, sessionId, ct);
        if (attempt is null && comparisons.Count == 0) return null;
        return new
        {
            decision,
            pad = attempt is null ? null : new
            {
                score = attempt.PadScore, minimum = attempt.PadMinimum, modelId = attempt.PadModelId,
                modelVersion = attempt.PadModelVersion, thresholdVersion = attempt.PadThresholdVersion,
            },
            faceComparisons = comparisons.Select(c => new
            {
                id = c.Id, document = c.DocumentKey, outcome = c.Outcome, modelId = c.ModelId, modelVersion = c.ModelVersion,
                thresholdVersion = c.ThresholdVersion, policyVersion = c.PolicyVersion,
            }),
        };
    }

    private static Task<LivenessAttempt?> LatestAttemptAsync(KycDbContext db, Guid sessionId, CancellationToken ct) =>
        db.LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == sessionId && a.State == LivenessAttemptState.FINAL)
            .OrderByDescending(a => a.AttemptNumber).FirstOrDefaultAsync(ct);

    private static Task<List<FaceComparison>> ComparisonsAsync(KycDbContext db, Guid sessionId, CancellationToken ct) =>
        db.FaceComparisons.AsNoTracking().Where(c => c.KycSessionId == sessionId && c.IsCurrent).OrderBy(c => c.DocumentKey).ToListAsync(ct);
}
