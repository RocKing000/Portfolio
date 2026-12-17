using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services.Liveness;

public sealed record LivenessChallengeDto(Guid ChallengeId, int AttemptNumber, int MaxAttempts, DateTimeOffset ExpiresAt,
    IReadOnlyList<LivenessInstructionDto> Steps, int MinFrames, int MaxFrames, string ContractVersion, string? ReadAloud = null);

public sealed record LivenessInstructionDto(string Step, string Instruction);

/// <summary>What the applicant is told. Never includes scores, thresholds, model names or per-frame data.</summary>
public sealed record LivenessStatusDto(
    bool Enabled, string State, string? Outcome, IReadOnlyList<string> ReasonCodes, string? Message,
    bool ChallengeCompleted, bool IdentityMatched, int AttemptsUsed, int MaxAttempts, bool CanRetry, string ContractVersion);

public sealed record LivenessSubmissionResult(LivenessStatusDto Liveness, Kyc.API.DTOs.SessionStateDto Session);

/// <summary>
/// What the automated challenge tells the applicant after each frame. Only the current instruction: not the remaining order,
/// no scores, thresholds or measurements.
/// </summary>
public sealed record LivenessStreamDto(
    Guid ChallengeId, int AttemptNumber, int MaxAttempts, string State, string Instruction, string? Hint, string? Action,
    int CompletedActions, int TotalActions, bool Captured, bool CanRetry, string? PadStatus, string? Outcome, string? Message,
    int NextSequence, DateTimeOffset ExpiresAt, string ContractVersion, string? ReadAloud = null);

/// <summary><see cref="Session"/> is present only when the session changed (selfie captured or attempt closed).</summary>
public sealed record LivenessStreamResult(LivenessStreamDto Liveness, Kyc.API.DTOs.SessionStateDto? Session);

/// <summary>Scoped carrier from the liveness submission to the biometric station processor within one request.</summary>
public sealed class LivenessRunContext
{
    public LivenessAttempt? Attempt { get; set; }
    public LivenessDecision? Decision { get; set; }
    /// <summary>This request stores a photograph the applicant sent to a person instead of completing the check.</summary>
    public bool Assisted { get; set; }
}


/// <summary>
/// Issues server-side challenges and turns Python measurements into an outcome. Frames exist only in memory for the duration of the
/// request: nothing but the first usable frame (stored as the SELFIE evidence under normal retention) is written to disk, so
/// "delete frames at the final outcome / after one hour when abandoned" is satisfied by construction.
/// </summary>
public sealed class LivenessService(KycDbContext db, IProcessingClient processing, IOptions<LivenessOptions> options,
    TimeProvider clock, ApprovedVerificationModels approved, ILogger<LivenessService> logger)
{
    public const string ContractVersion = "liveness-outcome/1.0";
    private LivenessOptions O => options.Value;

    public bool Enabled => O.Enabled;

    /// <summary>
    /// A PAD result counts only from a model approved in this build (none is). Anything else the analysis service reports is
    /// treated as no PAD at all: its availability and scores are dropped, so it can neither confirm liveness nor suspect a spoof.
    /// </summary>
    private LivenessAssessResponse ApprovedPadOnly(LivenessAssessResponse r) =>
        !r.Pad.Available || (r.Pad.ModelId is { } id && approved.Pad.Contains(id)) ? r : r with
        {
            Pad = r.Pad with { Available = false, Reason = "PAD_MODEL_NOT_APPROVED" },
            Frames = r.Frames.Select(f => f with { PadScore = null }).ToList(),
        };

    /// <summary>
    /// Issues a batch challenge, or returns the open one. Changes are saved by the caller, in one transaction with the check that
    /// the session is still as it was read.
    /// </summary>
    public async Task<LivenessChallengeDto> IssueAsync(Guid sessionId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureBatchAllowed();
        var now = clock.GetUtcNow();
        var attempts = await db.LivenessAttempts.Where(a => a.KycSessionId == sessionId).OrderBy(a => a.AttemptNumber).ToListAsync(ct);

        // Expire stale unsubmitted challenges lazily; a still-open challenge is returned again (idempotent issue).
        foreach (var a in attempts.Where(a => a.State == LivenessAttemptState.ISSUED && a.ExpiresAt <= now)) Expire(a, now);
        ReleaseAbandoned(attempts, now);
        var open = attempts.FirstOrDefault(a => a.State is LivenessAttemptState.ISSUED or LivenessAttemptState.PROCESSING);
        if (open is { State: LivenessAttemptState.ISSUED, ProgressJson: not null }) { Expire(open, now); open = null; }
        if (open is { State: LivenessAttemptState.ISSUED }) return ToChallenge(open);
        if (open is { State: LivenessAttemptState.PROCESSING })
            throw new WorkflowViolationException("LIVENESS_IN_PROGRESS", "A liveness check is already being processed.");

        if (attempts.Count >= O.MaxAttempts)
            throw new WorkflowViolationException("LIVENESS_ATTEMPTS_EXHAUSTED", "No liveness attempts remain for this session.");

        var steps = ChallengeGenerator.Generate(O);
        var attempt = new LivenessAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = sessionId, AttemptNumber = attempts.Count + 1, ChallengeId = Guid.NewGuid(),
            ChallengeSequence = string.Join(',', steps), State = LivenessAttemptState.ISSUED, IssuedAt = now,
            ExpiresAt = now.AddSeconds(O.ChallengeSeconds), PolicyVersion = O.PolicyVersion, SpokenSentence = SpokenSentence.Next(),
        };
        db.LivenessAttempts.Add(attempt);
        return ToChallenge(attempt);
    }

    /// <summary>Claims the attempt for processing (ISSUED -> PROCESSING, once). Returns the attempt, or throws a coded rejection.</summary>
    public async Task<LivenessAttempt> ClaimAsync(Guid sessionId, Guid challengeId, CancellationToken ct)
    {
        EnsureEnabled();
        EnsureBatchAllowed();
        var a = await db.LivenessAttempts.FirstOrDefaultAsync(x => x.KycSessionId == sessionId && x.ChallengeId == challengeId && x.ProgressJson == null, ct)
            ?? throw new WorkflowViolationException("CHALLENGE_UNKNOWN", "This liveness challenge is not valid for this session.");
        var now = clock.GetUtcNow();
        if (a.State == LivenessAttemptState.FINAL)
            throw new WorkflowViolationException("CHALLENGE_ALREADY_USED", "This liveness challenge has already been submitted.");
        if (a.State == LivenessAttemptState.PROCESSING)
            throw new WorkflowViolationException("LIVENESS_IN_PROGRESS", "This liveness challenge is already being processed.");
        if (a.State == LivenessAttemptState.EXPIRED || a.ExpiresAt <= now)
        {
            if (a.State == LivenessAttemptState.ISSUED) { Expire(a, now); await db.SaveChangesAsync(ct); }
            throw new WorkflowViolationException(LivenessReasons.ChallengeExpired, "This liveness challenge has expired. Start the check again.");
        }

        // Conditional update: exactly one submitter wins even with concurrent requests.
        var rows = await db.LivenessAttempts.Where(x => x.Id == a.Id && x.State == LivenessAttemptState.ISSUED)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, LivenessAttemptState.PROCESSING).SetProperty(x => x.SubmittedAt, now), ct);
        if (rows != 1) throw new WorkflowViolationException("CHALLENGE_ALREADY_USED", "This liveness challenge has already been submitted.");
        await db.Entry(a).ReloadAsync(ct);
        return a;
    }

    /// <summary>Measures and decides. Never throws for service trouble: that becomes RETRY_REQUIRED / SERVICE_UNAVAILABLE.</summary>
    public async Task<(LivenessDecision Decision, int BestFrame)> AssessAsync(LivenessAttempt attempt, IReadOnlyList<byte[]> frames, string contentType, string? requestId, CancellationToken ct)
    {
        var expected = attempt.ChallengeSequence.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var started = clock.GetTimestamp();
        LivenessAssessResponse? response = null;
        LivenessDecision decision;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(O.AssessmentTimeoutSeconds));
            response = ApprovedPadOnly(await processing.AssessLivenessAsync(new LivenessAssessRequest(requestId,
                frames.Select(f => new ImagePayload(Convert.ToBase64String(f), contentType)).ToList(), expected.ToList()), budget.Token));
            decision = LivenessPolicy.Decide(response, expected, O, frames.Count);
        }
        catch (ProcessingRejectedException)
        {
            decision = new(LivenessOutcome.RETRY_REQUIRED, [LivenessReasons.InsufficientUsableFrames],
                false, new(frames.Count, 0, null, null, null));
        }
        catch (Exception ex) when (ex is ProcessingUnavailableException or OperationCanceledException or HttpRequestException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Liveness assessment unavailable for attempt {Attempt}: {Type}", attempt.Id, ex.GetType().Name);
            decision = new(LivenessOutcome.INCONCLUSIVE, [LivenessReasons.ServiceUnavailable], false, new(frames.Count, 0, null, null, null));
        }

        // The frame kept as evidence: the usable frame closest to a straight-on pose (else the first frame).
        var best = response?.Frames.Where(f => f.FaceCount == 1 && f.Issues.Count == 0).OrderBy(f => Math.Abs(f.YawIndex ?? 1)).Select(f => f.Index).FirstOrDefault() ?? 0;
        if (best < 0 || best >= frames.Count) best = 0;
        attempt.FrameCount = frames.Count;
        attempt.DetectorId = response?.Provider;
        attempt.InjectionSignals = response?.InjectionAssessment is { } seen ? Signals(seen.Signals) : null;
        attempt.PadSimulated = response?.PadAssessment?.Outcome == Contracts.V1.CheckOutcome.SIMULATED;
        attempt.PadModelId = response?.Pad.ModelId;
        attempt.PadModelVersion = response?.Pad.ModelVersion;
        attempt.DurationMs = (int)clock.GetElapsedTime(started).TotalMilliseconds;
        return (decision, best);
    }

    /// <summary>Codes only, bounded: a signal name is never free text.</summary>
    private static string Signals(IReadOnlyList<string> signals)
    {
        var joined = string.Join(',', signals.Where(s => s.Length is > 0 and <= 40 && s.All(c => c is (>= 'A' and <= 'Z') or '_')).Distinct());
        return joined.Length > 256 ? joined[..256] : joined;
    }

    /// <summary>Writes the final outcome. The attempt becomes FINAL; any later submission is rejected.</summary>
    public void Finalise(LivenessAttempt attempt, LivenessDecision decision, Guid? evidenceId)
    {
        attempt.State = LivenessAttemptState.FINAL;
        attempt.Outcome = decision.Outcome.ToString();
        attempt.ReasonCodesJson = decision.ReasonsJson;
        attempt.ChallengeCompleted = decision.ChallengeCompleted;
        attempt.PadScore = decision.Confidence.PadMedian;
        attempt.PadMinimum = O.PadBonaFideThreshold;
        attempt.PadThresholdVersion = O.PadThresholdVersion;
        attempt.ConfidenceJson = JsonSerializer.Serialize(decision.Confidence);
        attempt.CompletedAt = clock.GetUtcNow();
        attempt.EvidenceId = evidenceId;
        // A streamed attempt is examined for repeated frames as they arrive; none noted means none was found.
        if (attempt.ProgressJson is not null && attempt.FrameCount > 0) attempt.InjectionSignals ??= "";
        DropFrameHash(attempt);
    }

    /// <summary>The last-frame hash only serves to skip a repeated frame while the attempt is open; no image hash is kept after.</summary>
    private static void DropFrameHash(LivenessAttempt a)
    {
        if (a.ProgressJson is null) return;
        var p = ReadProgress(a);
        p.LastHash = null;
        a.ProgressJson = WriteProgress(p);
    }

    public async Task<LivenessStatusDto> StatusAsync(Guid sessionId, CancellationToken ct)
    {
        if (!O.Enabled) return new(false, "DISABLED", null, [], null, false, false, 0, 0, false, ContractVersion);
        var now = clock.GetUtcNow();
        var attempts = await db.LivenessAttempts.AsNoTracking().Where(a => a.KycSessionId == sessionId).OrderBy(a => a.AttemptNumber).ToListAsync(ct);
        var last = attempts.LastOrDefault();
        if (last is null) return new(true, "NOT_STARTED", null, [], null, false, false, 0, O.MaxAttempts, true, ContractVersion);
        if (last.State == LivenessAttemptState.FINAL)
        {
            var reasons = JsonSerializer.Deserialize<List<string>>(last.ReasonCodesJson ?? "[]") ?? [];
            var outcome = Enum.Parse<LivenessOutcome>(last.Outcome!);
            return new(true, "FINAL", last.Outcome, reasons, LivenessMessages.For(outcome, reasons.FirstOrDefault()), last.ChallengeCompleted, false,
                attempts.Count, O.MaxAttempts, (outcome == LivenessOutcome.RETRY_REQUIRED || reasons.Contains(LivenessReasons.ServiceUnavailable)) && attempts.Count < O.MaxAttempts, ContractVersion);
        }
        var expired = last.State == LivenessAttemptState.EXPIRED || (last.State == LivenessAttemptState.ISSUED && last.ExpiresAt <= now);
        if (expired)
            return new(true, "EXPIRED", LivenessOutcome.RETRY_REQUIRED.ToString(), [LivenessReasons.ChallengeExpired],
                LivenessMessages.For(LivenessOutcome.RETRY_REQUIRED, LivenessReasons.ChallengeExpired), false, false, attempts.Count, O.MaxAttempts, attempts.Count < O.MaxAttempts, ContractVersion);
        return new(true, last.State.ToString(), null, [], null, false, false, attempts.Count, O.MaxAttempts, false, ContractVersion);
    }

    // automated (streamed) challenge

    private static readonly JsonSerializerOptions ProgressOptions = new(JsonSerializerDefaults.Web);

    public static StreamProgress ReadProgress(LivenessAttempt a) =>
        (a.ProgressJson is null ? null : JsonSerializer.Deserialize<StreamProgress>(a.ProgressJson, ProgressOptions)) ?? new StreamProgress();

    private static string WriteProgress(StreamProgress p) => JsonSerializer.Serialize(p, ProgressOptions);

    /// <summary>
    /// Issues a randomised automated challenge. An open one is resumed from the beginning with the same actions and deadline, so
    /// reloading the page neither burns an attempt nor re-rolls the order. Changes are saved by the caller.
    /// </summary>
    public async Task<(LivenessAttempt Attempt, StreamProgress Progress, bool Issued)> StartStreamAsync(Guid sessionId, CancellationToken ct)
    {
        EnsureEnabled();
        var now = clock.GetUtcNow();
        var attempts = await db.LivenessAttempts.Where(a => a.KycSessionId == sessionId).OrderBy(a => a.AttemptNumber).ToListAsync(ct);
        foreach (var a in attempts.Where(a => a.State == LivenessAttemptState.ISSUED && (a.ExpiresAt <= now || a.ProgressJson is null))) Expire(a, now);
        // No newer attempt is started over one that is still being measured: its answer would arrive already superseded.
        ReleaseAbandoned(attempts, now);
        if (attempts.Any(a => a.State == LivenessAttemptState.PROCESSING))
            throw new WorkflowViolationException("LIVENESS_IN_PROGRESS", "A liveness check is already being processed.");

        if (attempts.FirstOrDefault(a => a.State == LivenessAttemptState.ISSUED) is { } open)
        {
            var old = ReadProgress(open);
            var resumed = new StreamProgress { Actions = old.Actions, LastSequence = old.LastSequence, Frames = old.Frames, StartedAt = old.StartedAt, StepStartedAt = now };
            open.ProgressJson = WriteProgress(resumed);
            return (open, resumed, false);
        }
        if (attempts.Count >= O.MaxAttempts)
            throw new WorkflowViolationException("LIVENESS_ATTEMPTS_EXHAUSTED", "No liveness attempts remain. You can ask for a manual check.");

        var previous = attempts.LastOrDefault()?.ChallengeSequence.Split(',');
        var progress = new StreamProgress { Actions = StreamActions.Generate(O.BlinkExperimental, previous), StartedAt = now, StepStartedAt = now };
        var attempt = NewStreamAttempt(sessionId, attempts.Count + 1, string.Join(',', progress.Actions), progress, now);
        return (attempt, progress, true);
    }

    private LivenessAttempt NewStreamAttempt(Guid sessionId, int number, string sequence, StreamProgress progress, DateTimeOffset now)
    {
        var attempt = new LivenessAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = sessionId, AttemptNumber = number, ChallengeId = Guid.NewGuid(),
            ChallengeSequence = sequence, State = LivenessAttemptState.ISSUED, IssuedAt = now,
            // A person who was asked nothing was given no sentence.
            SpokenSentence = sequence == "ASSISTED" ? null : SpokenSentence.Next(),
            ExpiresAt = now.AddSeconds(O.StreamTotalSeconds), PolicyVersion = O.PolicyVersion, ProgressJson = WriteProgress(progress),
        };
        db.LivenessAttempts.Add(attempt);
        return attempt;
    }

    /// <summary>The open attempt, or a new one beyond the attempt limit: asking for a person is always possible.</summary>
    public async Task<LivenessAttempt> AssistedAttemptAsync(Guid sessionId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var attempts = await db.LivenessAttempts.Where(a => a.KycSessionId == sessionId).OrderBy(a => a.AttemptNumber).ToListAsync(ct);
        if (attempts.Any(a => a.State == LivenessAttemptState.PROCESSING))
            throw new WorkflowViolationException("LIVENESS_IN_PROGRESS", "A liveness check is already being processed.");
        return attempts.FirstOrDefault(a => a.State == LivenessAttemptState.ISSUED)
            ?? NewStreamAttempt(sessionId, attempts.Count + 1, "ASSISTED", new StreamProgress { StartedAt = now, StepStartedAt = now }, now);
    }

    public async Task<LivenessAttempt> GetStreamAttemptAsync(Guid sessionId, Guid challengeId, CancellationToken ct)
    {
        EnsureEnabled();
        var a = await db.LivenessAttempts.FirstOrDefaultAsync(x => x.KycSessionId == sessionId && x.ChallengeId == challengeId && x.ProgressJson != null, ct)
            ?? throw new WorkflowViolationException("CHALLENGE_UNKNOWN", "This liveness challenge is not valid for this session.");
        if (a.State != LivenessAttemptState.ISSUED)
            throw new WorkflowViolationException("CHALLENGE_ALREADY_USED", "This liveness check has already finished.");
        return a;
    }

    /// <summary>Measures one frame. A null frame means the service could not answer; the stream carries on.</summary>
    public async Task<(LivenessFrameObservation? Frame, LivenessAssessResponse? Response)> ObserveAsync(
        LivenessAttempt attempt, ValidatedImage image, string requestId, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(O.AssessmentTimeoutSeconds));
            var response = ApprovedPadOnly(await processing.AssessLivenessAsync(new LivenessAssessRequest(requestId,
                [new ImagePayload(Convert.ToBase64String(image.Content), image.ContentType)], null), budget.Token));
            return (response.Frames.FirstOrDefault(), response);
        }
        catch (Exception ex) when (ex is ProcessingUnavailableException or ProcessingRejectedException or OperationCanceledException or HttpRequestException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Liveness frame not assessed for attempt {Attempt}: {Type}", attempt.Id, ex.GetType().Name);
            return (null, null);
        }
    }

    /// <summary>Saves the counters. Two frames processed at once: the loser is told to carry on with a newer one.</summary>
    public async Task SaveProgressAsync(LivenessAttempt attempt, StreamProgress progress, CancellationToken ct)
    {
        attempt.ProgressJson = WriteProgress(progress);
        attempt.FrameCount = progress.Frames;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            throw new WorkflowViolationException("STALE_FRAME", "Another frame was processed first.");
        }
    }

    public LivenessStreamDto ToStream(LivenessAttempt a, StreamProgress p, string state, string? hint, LivenessDecision? decision = null)
    {
        var captured = decision is not null && a.EvidenceId is not null;
        var pad = decision is null ? null
            : decision.Reasons.Contains(LivenessReasons.PadBonaFide) ? PadStates.Confirmed
            : decision.Reasons.Contains(LivenessReasons.PadScoreLow) || decision.Reasons.Contains(LivenessReasons.PadScoreBorderline) ? PadStates.NotConfirmed
            : PadStates.Unavailable;
        var canRetry = decision is { Outcome: LivenessOutcome.RETRY_REQUIRED } && a.AttemptNumber < O.MaxAttempts;
        return new LivenessStreamDto(a.ChallengeId, a.AttemptNumber, O.MaxAttempts, state,
            decision is null ? LivenessStreamMachine.Instruction(p) : captured ? "Your selfie has been captured."
                : canRetry ? "Let us try again." : "The automated check has stopped.",
            LivenessStreamMachine.HintText(hint),
            decision is null && p.Phase != StreamPhase.NEUTRAL && p.Phase != StreamPhase.CAPTURE ? p.CurrentAction : null,
            p.Index, p.Actions.Count, captured, canRetry,
            pad, decision?.Outcome.ToString(),
            decision is null ? null : LivenessMessages.For(decision.Outcome, decision.PrimaryReason),
            p.LastSequence + 1, a.ExpiresAt, "liveness-stream/1.0", decision is null ? a.SpokenSentence : null);
    }

    private void EnsureBatchAllowed()
    {
        // The batch challenge has no blink step: while blink is required it would be a way around it.
        if (O.BlinkExperimental) throw new WorkflowViolationException("LIVENESS_BATCH_DISABLED", "Use the automated liveness check.");
    }

    public void EnsureEnabled()
    {
        if (!O.Enabled) throw new WorkflowViolationException("LIVENESS_DISABLED", "Liveness is not enabled.");
    }

    /// <summary>
    /// An attempt claimed by a request that died (crash, restart) never finishes: release it as a retryable service error once
    /// it is older than the measurement budget plus a margin. No frames exist anywhere, so nothing needs cleaning up.
    /// </summary>
    private void ReleaseAbandoned(IEnumerable<LivenessAttempt> attempts, DateTimeOffset now)
    {
        foreach (var a in attempts.Where(a => a.State == LivenessAttemptState.PROCESSING && a.SubmittedAt is { } at && at.AddSeconds(O.AssessmentTimeoutSeconds + 30) <= now))
        {
            a.State = LivenessAttemptState.FINAL;
            a.Outcome = nameof(LivenessOutcome.INCONCLUSIVE);
            a.ReasonCodesJson = JsonSerializer.Serialize(new[] { LivenessReasons.ServiceUnavailable });
            a.CompletedAt = now;
        }
    }

    private static void Expire(LivenessAttempt a, DateTimeOffset now)
    {
        a.State = LivenessAttemptState.EXPIRED;
        a.Outcome = nameof(LivenessOutcome.RETRY_REQUIRED);
        a.ReasonCodesJson = JsonSerializer.Serialize(new[] { LivenessReasons.ChallengeExpired });
        a.CompletedAt = now;
        DropFrameHash(a);
    }

    private LivenessChallengeDto ToChallenge(LivenessAttempt a) => new(a.ChallengeId, a.AttemptNumber, O.MaxAttempts, a.ExpiresAt,
        a.ChallengeSequence.Split(',').Select(s => new LivenessInstructionDto(s, ChallengeSteps.Instruction(s))).ToList(),
        O.MinFrames, O.MaxFrames, "liveness-challenge/1.0", a.SpokenSentence);
}
