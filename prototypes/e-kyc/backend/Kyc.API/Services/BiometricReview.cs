using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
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
        var state = await StateAsync(db, sessionId, ct);
        var comparisons = await ComparisonsAsync(db, sessionId, ct);
        if (state.Attempts.Count == 0 && comparisons.Count == 0) return null;
        var portraitIds = comparisons.Where(c => c.PortraitId != null).Select(c => c.PortraitId!.Value).ToList();
        var portraits = await db.DocumentPortraits.AsNoTracking().Where(p => portraitIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Status, ct);
        var current = state.Attempts.LastOrDefault();
        return new(
            state.Measured is { } measured ? Pad(measured) : null,
            comparisons.Select(c => new DocumentFaceDto(c.DocumentKey, c.DocumentType,
                c.PortraitId is { } id && portraits.TryGetValue(id, out var status) ? status : null, c.Outcome, c.ReasonCode,
                state.IsCurrent(c))).ToList(),
            current is null ? null : Attempt(current, state.Measured is null ? null : Pad(current)),
            state.Attempts.SkipLast(1).Select(a => Attempt(a, Pad(a))).ToList());
    }

    /// <summary>The provenance retained with a final human decision. No face scores, images or hashes.</summary>
    public static async Task<object?> DecisionRecordAsync(KycDbContext db, Guid sessionId, string decision, CancellationToken ct)
    {
        var state = await StateAsync(db, sessionId, ct);
        var comparisons = await ComparisonsAsync(db, sessionId, ct);
        if (state.Attempts.Count == 0 && comparisons.Count == 0) return null;
        var attempt = state.Measured;
        return new
        {
            decision,
            currentAttempt = state.Attempts.LastOrDefault() is { } last
                ? new { number = last.AttemptNumber, state = last.State.ToString() } : null,
            pad = attempt is null ? null : new
            {
                score = attempt.PadScore, minimum = attempt.PadMinimum, modelId = attempt.PadModelId,
                modelVersion = attempt.PadModelVersion, thresholdVersion = attempt.PadThresholdVersion,
            },
            faceComparisons = comparisons.Select(c => new
            {
                id = c.Id, document = c.DocumentKey, outcome = c.Outcome, current = state.IsCurrent(c), modelId = c.ModelId,
                modelVersion = c.ModelVersion, thresholdVersion = c.ThresholdVersion, policyVersion = c.PolicyVersion,
            }),
        };
    }

    private static PadScoreDto? Pad(LivenessAttempt a) => a.PadMinimum is { } minimum ? new(a.PadScore, minimum) : null;

    private static BiometricAttemptDto Attempt(LivenessAttempt a, PadScoreDto? pad) =>
        new(a.AttemptNumber, a.State.ToString(), pad);

    /// <summary>The attempts in the order they were started, and the images the case holds now.</summary>
    private sealed record State(IReadOnlyList<LivenessAttempt> Attempts, Guid? Selfie, IReadOnlySet<Guid> Held)
    {
        private LivenessAttempt? Newest => Attempts.Count == 0 ? null : Attempts[^1];

        /// <summary>The attempt whose measurements describe the case: the newest, finished, that kept the selfie now held.</summary>
        public LivenessAttempt? Measured =>
            Newest is { State: LivenessAttemptState.FINAL } a && Selfie is { } selfie && a.EvidenceId == selfie ? a : null;

        public bool IsCurrent(FaceComparison c) =>
            (c.SelfieEvidenceId is null || c.SelfieEvidenceId == Selfie) && (Newest is null || Measured is not null)
            && (c.DocumentEvidenceId is not { } page || Held.Contains(page));
    }

    private static async Task<State> StateAsync(KycDbContext db, Guid sessionId, CancellationToken ct)
    {
        var attempts = await db.LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == sessionId)
            .OrderBy(a => a.AttemptNumber).ToListAsync(ct);
        var evidence = await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == sessionId && e.IsCurrent).ToListAsync(ct);
        return new(attempts, evidence.Where(e => e.EvidenceType == EvidenceType.SELFIE).OrderByDescending(e => e.CapturedAt).FirstOrDefault()?.Id,
            evidence.Select(e => e.Id).ToHashSet());
    }

    private static Task<List<FaceComparison>> ComparisonsAsync(KycDbContext db, Guid sessionId, CancellationToken ct) =>
        db.FaceComparisons.AsNoTracking().Where(c => c.KycSessionId == sessionId && c.IsCurrent).OrderBy(c => c.DocumentKey).ToListAsync(ct);
}
