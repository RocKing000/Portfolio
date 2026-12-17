using System.Security.Cryptography;
using System.Text.Json;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Services;

/// <summary>
/// Automated liveness: frames arrive one at a time, the server runs the challenge and stores the selfie itself the moment the
/// conditions are met. There is no shutter and no client-side submit. Frames that are not the selfie are never stored.
/// </summary>
public sealed partial class KycSessionService
{
    public async Task<LivenessStreamResult> StartLivenessStreamAsync(Guid id, CancellationToken ct)
    {
        var (session, runtime) = await LoadForSelfieAsync(id, ct);
        var (attempt, progress, issued) = await liveness.StartStreamAsync(session.Id, ct);
        if (issued)
            // The order of actions is not written to the (applicant-visible) event log.
            runtime.RecordActivity(KycEventType.LIVENESS_CHALLENGE_ISSUED, "Liveness challenge issued",
                new { attempt = attempt.AttemptNumber, actions = progress.Actions.Count });
        // Starting is checked against the session as it was read: a request overtaken by completion or expiry adds nothing.
        sessions.TouchSession(session);
        await SaveAsync(session, runtime, ct);
        return new(liveness.ToStream(attempt, progress, StreamStates.ChallengePending, null), null);
    }

    public async Task PrepareFaceMatchAsync(Guid id, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        runtime.EnsureCaptureAllowed(EvidenceType.SELFIE);
        if (!faceMatch.Enabled) return;
        // Events are appended on their own so that this never competes with the liveness frames for the session row.
        var events = new List<KycSessionEvent>();
        await faceMatch.PreparePortraitsAsync(session, data => events.Add(new KycSessionEvent
        {
            KycSessionId = session.Id, EventType = KycEventType.FACE_MATCH_EVIDENCE_READ, Station = runtime.CurrentStation,
            Message = "Evidence read for face matching", DataJson = JsonSerializer.Serialize(data, Json), OccurredAt = clock.GetUtcNow(),
        }), ct);
        sessions.AddEvents(events);
        await sessions.SaveChangesAsync(ct);
    }

    public async Task<LivenessStreamResult> SubmitLivenessFrameAsync(Guid id, Guid challengeId, int sequence, IFormFile? file, CancellationToken ct)
    {
        var (session, runtime) = await LoadForSelfieAsync(id, ct);
        var image = await CaptureFileValidator.ValidateAsync(file, livenessOptions.Value.MaxFrameBytes, ct);
        var attempt = await liveness.GetStreamAttemptAsync(session.Id, challengeId, ct);
        var progress = LivenessService.ReadProgress(attempt);
        if (sequence <= progress.LastSequence)
            throw new WorkflowViolationException("STALE_FRAME", "This frame is older than one already received.");
        progress.LastSequence = sequence;

        var now = clock.GetUtcNow();
        var o = livenessOptions.Value;
        if (now > attempt.ExpiresAt)
            return await FailStreamAsync(session, runtime, attempt, progress, LivenessReasons.ChallengeExpired, null, null, ct);
        if (progress.Frames >= o.StreamMaxFrames)
            return await FailStreamAsync(session, runtime, attempt, progress, LivenessReasons.FrameLimit, null, null, ct);

        // A frame identical to the previous one proves nothing: it is acknowledged and not counted.
        var hash = Convert.ToHexString(SHA256.HashData(image.Content));
        if (hash == progress.LastHash && (now - progress.StepStartedAt).TotalSeconds <= o.StreamStepSeconds)
        {
            attempt.InjectionSignals = "DUPLICATE_FRAME";
            await liveness.SaveProgressAsync(attempt, progress, ct);
            return new(liveness.ToStream(attempt, progress, StreamStates.ChallengePending, null), null);
        }
        progress.LastHash = hash;

        var (frame, response) = await liveness.ObserveAsync(attempt, image, $"{session.Reference}-LIVE-{attempt.AttemptNumber}-{sequence}", ct);
        if (frame is null)
        {
            await liveness.SaveProgressAsync(attempt, progress, ct);
            return new(liveness.ToStream(attempt, progress, StreamStates.ChallengePending, "SERVICE_BUSY"), null);
        }

        var step = LivenessStreamMachine.Advance(progress, frame, o.BlinkExperimental, now, o);
        attempt.DetectorId = response!.Provider;
        attempt.PadModelId = response.Pad.ModelId;
        attempt.PadModelVersion = response.Pad.ModelVersion;
        var oneFace = frame.FaceCount == 1;
        if (step.Failure is not null)
            return await FailStreamAsync(session, runtime, attempt, progress, step.Failure, oneFace ? image : null, response, ct);
        if (!step.Capture)
        {
            await liveness.SaveProgressAsync(attempt, progress, ct);
            return new(liveness.ToStream(attempt, progress, step.State, step.Hint), null);
        }

        // Every action observed, face present, still and sharp: decide, and keep exactly this frame as the selfie.
        var scores = progress.PadScores.Order().ToList();
        var confidence = new LivenessConfidence(progress.Frames, progress.UsableFrames,
            scores.Count == 0 ? null : scores[scores.Count / 2], scores.Count == 0 ? null : scores[0], frame.DetectorScore);
        var decision = LivenessPolicy.ApplyPad(response.Pad.Available, scores, o, challengeDone: true, confidence);
        return await StoreStreamSelfieAsync(session, runtime, attempt, progress, decision, image, ct);
    }

    /// <summary>Faults of the picture itself, or a second person. A face the detector cannot find is not in this list.</summary>
    private static readonly HashSet<string> AssistedBlockingIssues =
        ["MULTIPLE_FACES", "TOO_DARK", "OVEREXPOSED", "BLURRY", "LOW_CONTRAST", "LOW_RESOLUTION", "GLARE", "POOR_LIGHT", "IMAGE_REJECTED"];

    /// <summary>
    /// For someone who cannot do the actions, or whose face is not detected: one photograph, no challenge, straight to a person.
    /// It can never pass and is never a rejection. Available whether or not liveness is switched on.
    /// </summary>
    public async Task<LivenessStreamResult> RequestAssistedReviewAsync(Guid id, IFormFile? file, CancellationToken ct)
    {
        var (session, runtime) = await LoadForSelfieAsync(id, ct, livenessRequired: false);
        var image = await CaptureFileValidator.ValidateAsync(file, livenessOptions.Value.MaxFrameBytes, ct);

        // With the analysis service down the photograph is still accepted: a person looks at it either way.
        IReadOnlyList<string>? issues = null;
        try
        {
            issues = (await processing.CheckCaptureAsync(new CaptureCheckRequest(null,
                new ImagePayload(Convert.ToBase64String(image.Content), image.ContentType), "SELFIE", null, true), ct)).Issues;
        }
        catch (ProcessingUnavailableException) { }
        catch (ProcessingRejectedException) { issues = ["IMAGE_REJECTED"]; }
        if (issues?.Where(AssistedBlockingIssues.Contains).ToList() is { Count: > 0 } blocking)
            throw new WorkflowViolationException("CAPTURE_NOT_USABLE",
                $"This photo cannot be used ({string.Join(", ", blocking)}). Face the light, hold still, make sure only you are visible, then try again.");

        var enabled = livenessOptions.Value.Enabled;
        runtime.RecordActivity(KycEventType.ASSISTED_REVIEW_REQUESTED, "Applicant asked for a person to complete the selfie step",
            new { livenessEnabled = enabled, faceDetected = issues is null ? (bool?)null : !issues.Contains("NO_FACE") });
        runtime.RequireManualReview("Assisted review requested by the applicant");

        if (!enabled)
        {
            liveRun.Assisted = true;
            await StoreAndProcessAsync(session, runtime, EvidenceType.SELFIE, image, ct);
            const string sent = "Your photo has been sent to a reviewer, who will complete the check.";
            return new(new LivenessStreamDto(Guid.Empty, 0, 0, StreamStates.Inconclusive, sent, null, null, 0, 0, true, false,
                null, null, sent, 0, clock.GetUtcNow(), "liveness-stream/1.0"), State(session, runtime));
        }

        var attempt = await liveness.AssistedAttemptAsync(session.Id, ct);
        var (frame, _) = await liveness.ObserveAsync(attempt, image, $"{session.Reference}-ASSIST", ct);
        if (frame is { FaceCount: > 1 })
            throw new WorkflowViolationException("FACE_REQUIRED", "Only you should be visible. Then try again.");
        var decision = new LivenessDecision(LivenessOutcome.INCONCLUSIVE, [LivenessReasons.AssistedReview], false,
            new(1, frame is null ? 0 : 1, null, null, frame?.DetectorScore));
        return await StoreStreamSelfieAsync(session, runtime, attempt, LivenessService.ReadProgress(attempt), decision, image, ct);
    }

    private async Task<(KycSession, WorkflowRuntime)> LoadForSelfieAsync(Guid id, CancellationToken ct, bool livenessRequired = true)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
            throw new WorkflowViolationException("STATION_TIMED_OUT", runtime.StatusMessage ?? "The station timed out.");
        }
        runtime.EnsureCaptureAllowed(EvidenceType.SELFIE);
        if (livenessRequired) liveness.EnsureEnabled();
        return (session, runtime);
    }

    private async Task<LivenessStreamResult> StoreStreamSelfieAsync(KycSession session, WorkflowRuntime runtime, LivenessAttempt attempt,
        StreamProgress progress, LivenessDecision decision, ValidatedImage image, CancellationToken ct)
    {
        runtime.RecordActivity(KycEventType.LIVENESS_OUTCOME, "Liveness assessed",
            new { outcome = decision.Outcome.ToString(), reasons = decision.Reasons, attempt = attempt.AttemptNumber });
        liveRun.Attempt = attempt;
        liveRun.Decision = decision;
        attempt.ProgressJson = JsonSerializer.Serialize(progress, Json);
        attempt.FrameCount = progress.Frames;
        // One unit of work: if the evidence cannot be stored the attempt stays open and the next good frame captures again.
        await StoreAndProcessAsync(session, runtime, EvidenceType.SELFIE, image, ct, id => liveness.Finalise(attempt, decision, id));

        var state = decision.Outcome == LivenessOutcome.LIVE_CONFIRMED ? StreamStates.Captured : StreamStates.Inconclusive;
        return new(liveness.ToStream(attempt, progress, state, null, decision), State(session, runtime));
    }

    private async Task<LivenessStreamResult> FailStreamAsync(KycSession session, WorkflowRuntime runtime, LivenessAttempt attempt,
        StreamProgress progress, string reason, ValidatedImage? usable, LivenessAssessResponse? response, CancellationToken ct)
    {
        var exhausted = attempt.AttemptNumber >= livenessOptions.Value.MaxAttempts;
        var confidence = new LivenessConfidence(progress.Frames, progress.UsableFrames, null, null, null);
        // Last attempt used and a face is in front of the camera: hand over to a person with that frame.
        if (exhausted && usable is not null)
            return await StoreStreamSelfieAsync(session, runtime, attempt, progress,
                new(LivenessOutcome.INCONCLUSIVE, [LivenessReasons.AttemptsExhausted, reason], false, confidence), usable, ct);

        // With no face to hand over, the applicant is told to ask a person rather than to try again.
        var decision = new LivenessDecision(LivenessOutcome.RETRY_REQUIRED,
            exhausted ? [LivenessReasons.AttemptsExhausted, reason] : [reason], false, confidence);
        attempt.ProgressJson = JsonSerializer.Serialize(progress, Json);
        attempt.FrameCount = progress.Frames;
        liveness.Finalise(attempt, decision, null);
        runtime.RecordActivity(KycEventType.LIVENESS_OUTCOME, "Liveness assessed",
            new { outcome = decision.Outcome.ToString(), reasons = decision.Reasons, attempt = attempt.AttemptNumber });
        await SaveAsync(session, runtime, ct);
        return new(liveness.ToStream(attempt, progress, StreamStates.ChallengeFailed, null, decision), State(session, runtime));
    }
}
