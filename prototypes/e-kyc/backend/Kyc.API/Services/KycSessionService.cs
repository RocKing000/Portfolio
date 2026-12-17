using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.FaceMatch;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Shadow;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

public interface IKycSessionService
{
    Task<CreateSessionResponse> CreateAsync(string? clientIp, CancellationToken ct);
    Task<SessionStateDto> GetStateAsync(Guid id, CancellationToken ct);
    Task<SessionStateDto> StartAsync(Guid id, StartSessionRequest request, CancellationToken ct);
    Task<SessionStateDto> CaptureAsync(Guid id, EvidenceType type, IFormFile? file, CancellationToken ct, string? captureMethod = null);
    Task<SessionStateDto> ProcessAsync(Guid id, CancellationToken ct);
    Task<LivenessChallengeDto> IssueLivenessChallengeAsync(Guid id, CancellationToken ct);
    Task<LivenessSubmissionResult> SubmitLivenessAsync(Guid id, Guid challengeId, IReadOnlyList<IFormFile> files, CancellationToken ct);
    Task<LivenessStreamResult> StartLivenessStreamAsync(Guid id, CancellationToken ct);
    /// <summary>Measures the document portraits while the applicant is busy with the selfie step. Decides nothing.</summary>
    Task PrepareFaceMatchAsync(Guid id, CancellationToken ct);
    /// <summary>Whether a camera frame is worth uploading for automatic capture. Stores and decides nothing.</summary>
    Task<CaptureCheckDto> CheckCaptureAsync(Guid id, bool selfie, string? requirementKey, string? sideKey, IFormFile? file, CancellationToken ct);
    Task<LivenessStreamResult> SubmitLivenessFrameAsync(Guid id, Guid challengeId, int sequence, IFormFile? file, CancellationToken ct);
    Task<LivenessStreamResult> RequestAssistedReviewAsync(Guid id, IFormFile? file, CancellationToken ct);
    Task<LivenessStatusDto> GetLivenessStatusAsync(Guid id, CancellationToken ct);
    Task<SessionStateDto> CancelAsync(Guid id, string? reason, CancellationToken ct);
    Task<List<SessionEventDto>> GetEventsAsync(Guid id, CancellationToken ct);
    Task<KycResultDto> GetResultAsync(Guid id, CancellationToken ct);
    /// <summary>The current OCR result with the primary identifier masked; null before OCR has run.</summary>
    Task<OcrResultDto?> GetOcrAsync(Guid id, CancellationToken ct);
    Task<bool> ValidateAccessTokenAsync(Guid id, string token, CancellationToken ct);
    /// <summary>Applicant requirements overview computed from the session snapshot (UsesRequirements=false for legacy sessions).</summary>
    Task<RequirementsOverviewDto> GetRequirementsAsync(Guid id, CancellationToken ct);
    /// <summary>Skips an optional requirement (server-authoritative, persisted, audited).</summary>
    Task<RequirementCaptureResultDto> SkipRequirementAsync(Guid id, string requirementKey, CancellationToken ct);
    Task<RequirementCaptureResultDto> CaptureRequirementAsync(Guid id, string requirementKey, string sideKey, int? expectedAttempt, IFormFile? file, CancellationToken ct, string? captureMethod = null);
    /// <summary>Identified journey: the first (primary) page of the identity document, or a replacement of it.</summary>
    Task<IdentityPageResultDto> SubmitPrimaryPageAsync(Guid id, string? idempotencyKey, IFormFile? file, CancellationToken ct);
    /// <summary>Identified journey: the next required page of the established route.</summary>
    Task<IdentityPageResultDto> SubmitAdditionalPageAsync(Guid id, string? idempotencyKey, IFormFile? file, CancellationToken ct);
    /// <summary>Expires an abandoned session. Returns false if it was already terminal.</summary>
    Task<bool> ExpireAsync(Guid id, string reason, CancellationToken ct);
}

public sealed partial class KycSessionService(
    FaceMatch.FaceMatchService faceMatch,
    IProcessingClient processing,
    IKycSessionRepository sessions,
    IWorkflowRepository workflows,
    IEvidenceStorage storage,
    IEnumerable<IStationProcessor> processors,
    IOptions<StorageOptions> storageOptions,
    IOptions<ProcessingOptions> processingOptions,
    IDocumentOcrService ocr,
    TimeProvider clock,
    ShadowQualityCapture shadowCapture,
    ShadowQualitySubmitter shadowSubmitter,
    LivenessService liveness,
    LivenessRunContext liveRun,
    IOptions<LivenessOptions> livenessOptions,
    CasePurgeService casePurge,
    IOptions<RetentionOptions> retentionOptions,
    IAutomatedApprovalGate approvalGate,
    AssessmentOrchestrator assessments,
    Data.KycDbContext db,
    Identification.RouteLifecycleService lifecycle,
    Identification.IRoutingFuse routingFuse,
    ILogger<KycSessionService> logger) : IKycSessionService
{
    public const string Disclaimer =
        "DEMO RESULT: some checks in this build are simulated, no face-matching or presentation-attack model is approved, " +
        "and document text read by OCR is not verified with any issuer. This outcome is NOT an identity verification and must not be relied upon.";

    private static readonly MaskingPolicyService Masking = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // commands

    public async Task<CreateSessionResponse> CreateAsync(string? clientIp, CancellationToken ct)
    {
        var version = await workflows.GetDefaultPublishedAsync(ct)
            ?? throw new WorkflowViolationException("NO_PUBLISHED_WORKFLOW", "No published workflow is available.");
        var snapshot = DefaultWorkflow.ToSnapshot(version);
        EnsureRoutingOpen(snapshot);
        var runtime = WorkflowRuntime.Create(snapshot, clock);

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var session = new KycSession
        {
            Id = Guid.NewGuid(),
            Reference = NewReference(),
            WorkflowVersionId = version.Id,
            WorkflowVersionNumber = version.VersionNumber,
            ConfigurationSnapshotJson = JsonSerializer.Serialize(snapshot, Json),
            StationProgressJson = "[]",
            AccessTokenHash = HashToken(token),
            ClientIp = clientIp,
            RawPurgeOnDecision = true,
        };
        Apply(session, runtime);
        sessions.Add(session);
        if (snapshot.UsesRequirements)
        {
            // Deterministic progress rows for every requirement x side, saved atomically with the session. Legacy snapshots get none.
            var rows = NewProgressRows(session.Id, snapshot);
            sessions.AddProgress(rows);
            runtime.RecordActivity(KycEventType.REQUIREMENT_PROGRESS_INITIALIZED, $"Requirement progress initialised ({rows.Count} sides)", new { sides = rows.Count });
        }
        PersistEvents(session, runtime);
        await sessions.SaveChangesAsync(ct);
        logger.LogInformation("KYC session {Reference} created with workflow v{Version}", session.Reference, version.VersionNumber);
        return new CreateSessionResponse(State(session, runtime), token);
    }

    /// <summary>A routed version takes no session and identifies no page while the fuse is closed, whenever the session was opened.</summary>
    private void EnsureRoutingOpen(WorkflowSnapshot snapshot)
    {
        var closed = routingFuse.ClosedReasons(snapshot);
        if (closed.Count > 0)
            throw new WorkflowViolationException("ROUTING_CLOSED", "Identified-route sessions are not open here: " + string.Join("; ", closed));
    }

    public async Task<SessionStateDto> GetStateAsync(Guid id, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
        }
        return State(session, runtime);
    }

    public async Task<SessionStateDto> StartAsync(Guid id, StartSessionRequest request, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
            if (runtime.IsTerminal) return State(session, runtime);
        }
        runtime.Start(new
        {
            cameraCount = request.CameraCount,
            facingMode = request.FacingMode,
            resolution = request.Width is > 0 ? $"{request.Width}x{request.Height}" : null,
        });
        await SaveAsync(session, runtime, ct);
        logger.LogInformation("KYC session {Reference} started", session.Reference);
        return State(session, runtime);
    }

    public async Task<SessionStateDto> CaptureAsync(Guid id, EvidenceType type, IFormFile? file, CancellationToken ct, string? captureMethod = null)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        var method = ParseCaptureMethod(captureMethod);
        await ApplyTimeoutAsync(session, runtime, method, ct);

        // Validate workflow position first, then the file, and only then write to disk.
        runtime.EnsureCaptureAllowed(type);
        // With liveness enabled a selfie can only enter through the server-issued challenge, never as a plain upload.
        if (type == EvidenceType.SELFIE && livenessOptions.Value.Enabled)
            throw new WorkflowViolationException("LIVENESS_REQUIRED", "The selfie must be captured through the liveness check.");
        // A selfie asks for a person through its own route, which also records the liveness situation.
        if (method == CaptureMethodKind.ASSISTED && type == EvidenceType.SELFIE)
            throw new WorkflowViolationException("ASSISTED_NOT_AVAILABLE", "Use the assisted selfie option.");
        var image = await CaptureFileValidator.ValidateAsync(file, storageOptions.Value.MaxUploadBytes, ct);
        FrameCheck? checkedFrame = null;
        if (method != CaptureMethodKind.AUTOMATIC)
        {
            checkedFrame = await CheckFrameAsync(method, type == EvidenceType.SELFIE, null, type != EvidenceType.DOCUMENT_BACK, image, ct);
            RecordFallbackCapture(runtime, method, type, null, null, checkedFrame.Issues);
        }
        if (type == EvidenceType.DOCUMENT_FRONT) await WaiveBackIfPanAsync(runtime, checkedFrame, image, ct);
        await StoreAndProcessAsync(session, runtime, type, image, ct);
        return State(session, runtime);
    }

    // Phase 3: liveness

    /// <summary>
    /// PAN needs only its front. The legacy flow does not know the type until the front is read, so the server recognises it here;
    /// if it cannot, the back is asked for as before. Sessions created before the rule keep their requirement.
    /// </summary>
    private async Task WaiveBackIfPanAsync(WorkflowRuntime runtime, FrameCheck? already, ValidatedImage image, CancellationToken ct)
    {
        var config = runtime.Snapshot[StationKey.DOCUMENT_CAPTURE];
        if (!config.PanFrontOnly || !config.RequireBackSide || runtime.CurrentProgress.Captured.Contains(EvidenceType.DOCUMENT_BACK)) return;
        var detected = already?.DetectedType;
        if (already is null)
        {
            try
            {
                detected = (await processing.CheckCaptureAsync(new CaptureCheckRequest(null,
                    new ImagePayload(Convert.ToBase64String(image.Content), image.ContentType), "DOCUMENT", null, true), ct)).DetectedType;
            }
            catch (Exception e) when (e is ProcessingUnavailableException or ProcessingRejectedException) { return; }
        }
        if (detected == "PAN") runtime.WaiveDocumentBack(detected);
    }

    public async Task<LivenessChallengeDto> IssueLivenessChallengeAsync(Guid id, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
            throw new WorkflowViolationException("STATION_TIMED_OUT", runtime.StatusMessage ?? "The station timed out.");
        }
        runtime.EnsureCaptureAllowed(EvidenceType.SELFIE);
        var challenge = await liveness.IssueAsync(session.Id, ct);
        runtime.RecordActivity(KycEventType.LIVENESS_CHALLENGE_ISSUED, "Liveness challenge issued",
            new { attempt = challenge.AttemptNumber, steps = challenge.Steps.Select(s => s.Step) });
        sessions.TouchSession(session);
        await SaveAsync(session, runtime, ct);
        return challenge;
    }

    public Task<LivenessStatusDto> GetLivenessStatusAsync(Guid id, CancellationToken ct) => liveness.StatusAsync(id, ct);

    public async Task<LivenessSubmissionResult> SubmitLivenessAsync(Guid id, Guid challengeId, IReadOnlyList<IFormFile> files, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.CheckTimeout())
        {
            await SaveAsync(session, runtime, ct);
            throw new WorkflowViolationException("STATION_TIMED_OUT", runtime.StatusMessage ?? "The station timed out.");
        }
        runtime.EnsureCaptureAllowed(EvidenceType.SELFIE);
        var opts = livenessOptions.Value;
        if (files.Count < opts.MinFrames || files.Count > opts.MaxFrames)
            throw new WorkflowViolationException("LIVENESS_FRAME_COUNT", $"Between {opts.MinFrames} and {opts.MaxFrames} frames are required.");

        // Validate every frame before the challenge is consumed, so a malformed upload does not burn an attempt.
        var images = new List<ValidatedImage>();
        foreach (var f in files) images.Add(await CaptureFileValidator.ValidateAsync(f, opts.MaxFrameBytes, ct));

        var attempt = await liveness.ClaimAsync(session.Id, challengeId, ct);
        (LivenessDecision decision, int best) assessed;
        try
        {
            assessed = await liveness.AssessAsync(attempt, images.Select(i => i.Content).ToList(), images[0].ContentType, $"{session.Reference}-LIVE-{attempt.AttemptNumber}", ct);
        }
        catch
        {
            // The attempt was claimed but never measured (e.g. the request was aborted): close it as a retryable service error.
            attempt.State = LivenessAttemptState.FINAL;
            attempt.Outcome = nameof(LivenessOutcome.INCONCLUSIVE);
            attempt.ReasonCodesJson = System.Text.Json.JsonSerializer.Serialize(new[] { LivenessReasons.ServiceUnavailable });
            attempt.CompletedAt = clock.GetUtcNow();
            await sessions.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        var decision = assessed.decision;

        var attemptsUsed = attempt.AttemptNumber;
        var retryable = decision.Outcome == LivenessOutcome.RETRY_REQUIRED
            || (decision.Outcome == LivenessOutcome.INCONCLUSIVE && decision.PrimaryReason == LivenessReasons.ServiceUnavailable);
        var exhausted = retryable && attemptsUsed >= opts.MaxAttempts;
        if (exhausted)
            decision = new LivenessDecision(LivenessOutcome.INCONCLUSIVE, [LivenessReasons.AttemptsExhausted, .. decision.Reasons], decision.ChallengeCompleted, decision.Confidence);

        runtime.RecordActivity(KycEventType.LIVENESS_OUTCOME, "Liveness assessed", new { outcome = decision.Outcome.ToString(), reasons = decision.Reasons, attempt = attemptsUsed });
        if (retryable && !exhausted)
        {
            // The applicant stays on the selfie station and may start another challenge. Nothing is stored: the frames are discarded here.
            liveness.Finalise(attempt, decision, null);
            await SaveAsync(session, runtime, ct);
            return new LivenessSubmissionResult(await liveness.StatusAsync(session.Id, ct), State(session, runtime));
        }

        // Final outcome: keep only the chosen frame as the selfie evidence (normal encryption and retention apply).
        liveRun.Attempt = attempt;
        liveRun.Decision = decision;
        var chosen = images[assessed.best];
        await StoreAndProcessAsync(session, runtime, EvidenceType.SELFIE, chosen, ct, id => liveness.Finalise(attempt, decision, id));
        return new LivenessSubmissionResult(await liveness.StatusAsync(session.Id, ct), State(session, runtime));
    }

    private async Task<Guid> StoreAndProcessAsync(KycSession session, WorkflowRuntime runtime, EvidenceType type, ValidatedImage image,
        CancellationToken ct, Action<Guid>? onStored = null)
    {
        await sessions.SupersedeEvidenceAsync(session.Id, type, ct);
        var key = await storage.SaveAsync(session.Id, type, image.Content, image.Extension, ct);
        try
        {
            var evidenceId = Guid.NewGuid();
            sessions.AddEvidence(new CapturedEvidence
            {
                Id = evidenceId,
                KycSessionId = session.Id,
                EvidenceType = type,
                StorageKey = key,
                ContentType = image.ContentType,
                SizeBytes = image.Content.LongLength,
                Sha256 = Convert.ToHexString(SHA256.HashData(image.Content)),
                Attempt = AttemptFor(runtime, type),
                CapturedAt = clock.GetUtcNow(),
            });
            runtime.RecordCapture(type);

            // Before the stations run: the assessments and the gate must read the attempt this image belongs to, not an earlier one.
            // Nothing is saved until the end, so a failure leaves the attempt open as before.
            onStored?.Invoke(evidenceId);
            await RunAutomaticStationsAsync(session, runtime, ct);
            await SaveAsync(session, runtime, ct);
            return evidenceId;
        }
        catch
        {
            // Nothing refers to the file (the save failed or was refused): do not leave it behind.
            try { await storage.DeleteAsync(key, CancellationToken.None); } catch { /* best effort */ }
            throw;
        }
    }

    public async Task<SessionStateDto> ProcessAsync(Guid id, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (!runtime.RequiresProcessing)
            throw new WorkflowViolationException("NO_PROCESSING_PENDING", "There is no pending processing for this session.");
        if (runtime.UsesRequirements)
            await VerifyAndReconcileAsync(session, runtime, await EnsureProgressAsync(session, runtime, ct), completeCapture: false, ct);
        else
            await RunAutomaticStationsAsync(session, runtime, ct);
        await SaveAsync(session, runtime, ct);
        return State(session, runtime);
    }

    public async Task<SessionStateDto> CancelAsync(Guid id, string? reason, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        runtime.Cancel(string.IsNullOrWhiteSpace(reason) ? "Cancelled by the user" : reason.Trim());
        await SaveAsync(session, runtime, ct);
        return State(session, runtime);
    }

    public async Task<bool> ExpireAsync(Guid id, string reason, CancellationToken ct)
    {
        var (session, runtime) = await LoadAsync(id, ct);
        if (runtime.IsTerminal) return false;
        runtime.Expire(reason);
        // The deletion schedule is recorded with the expiry itself. A case sent to a person instead has none.
        if (runtime.Status == SessionStatus.EXPIRED && runtime.CompletedAt is { } expiredAt)
            sessions.AddExpiredPurge(ExpiredEvidenceService.NewRecord(id, expiredAt, retentionOptions.Value));
        await SaveAsync(session, runtime, ct);
        logger.LogInformation("KYC session {Reference} closed by the expiry sweep as {Status}: {Reason}", session.Reference, runtime.Status, reason);
        return true;
    }

    // queries

    public async Task<List<SessionEventDto>> GetEventsAsync(Guid id, CancellationToken ct)
    {
        _ = await sessions.GetAsync(id, ct) ?? throw new KeyNotFoundException("Session not found.");
        var events = await sessions.GetEventsAsync(id, ct);
        return events.Select(ToDto).ToList();
    }

    public async Task<KycResultDto> GetResultAsync(Guid id, CancellationToken ct)
    {
        var session = await sessions.GetAsync(id, ct) ?? throw new KeyNotFoundException("Session not found.");
        var results = await sessions.GetResultsAsync(id, currentOnly: true, ct);
        var byException = session.ReviewStatus == ReviewStatus.APPROVED && await db.DecisionEvents.AsNoTracking().AnyAsync(
            e => e.KycSessionId == id && e.EventType == Contracts.V1.EventType.EXCEPTION_APPROVED, ct);
        return BuildResult(session, results, await ocr.GetCurrentAsync(id, isAdministrator: false, ct)) with { ApprovedByException = byException };
    }

    public async Task<OcrResultDto?> GetOcrAsync(Guid id, CancellationToken ct)
    {
        _ = await sessions.GetAsync(id, ct) ?? throw new KeyNotFoundException("Session not found.");
        return await ocr.GetCurrentAsync(id, isAdministrator: false, ct);
    }

    public async Task<bool> ValidateAccessTokenAsync(Guid id, string token, CancellationToken ct)
    {
        var session = await sessions.GetAsync(id, ct);
        if (session is null) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(session.AccessTokenHash), Encoding.ASCII.GetBytes(HashToken(token)));
    }

    public static KycResultDto BuildResult(KycSession session, List<VerificationResult> results, OcrResultDto? ocr = null)
    {
        var checks = results.Select(ToDto).ToList();
        var fields = new List<ResultFieldDto>();
        if (ocr is not null)
        {
            fields.AddRange(ocr.Fields.Where(f => (f.Value ?? f.MaskedValue) is not null).Select(f =>
                new ResultFieldDto(f.Name, (f.Value ?? f.MaskedValue)!, Math.Min(f.OcrConfidence, f.ExtractionConfidence), f.Side ?? "FRONT")));
        }
        else
        {
            // Phase 1 / 1.1 rows (mock OCR JSON): the same masking policy applies when they are read.
            foreach (var r in results.Where(r => r.CheckType == CheckType.OCR && r.ResultJson is not null))
            {
                OcrResponse? legacy;
                try { legacy = JsonSerializer.Deserialize<OcrResponse>(r.ResultJson!, Json); }
                catch (JsonException) { continue; }
                if (legacy is null) continue;
                fields.AddRange(legacy.ExtractedData.Select(kv => new ResultFieldDto(kv.Key,
                    Masking.Display(session.DocumentType ?? legacy.DocumentType, kv.Key, kv.Value) ?? "",
                    legacy.Confidence.TryGetValue(kv.Key, out var c) ? c : null, legacy.Side)));
            }
        }

        var warnings = new List<string>();
        if (ocr is { IsMock: false })
        {
            warnings.Add("Document text was read by a local OCR engine. It has not been verified with the issuing authority.");
            // Name only what really was simulated: the face comparison and the automated liveness check are not mocks.
            var simulated = results.Where(r => r.IsMock && r.CheckType is CheckType.FACE_MATCH or CheckType.LIVENESS or CheckType.FRAUD_DETECTION
                    or CheckType.DOCUMENT_DETECTION or CheckType.QR_BARCODE)
                .Select(r => r.CheckType switch
                {
                    CheckType.FACE_MATCH => "face match", CheckType.LIVENESS => "liveness", CheckType.DOCUMENT_DETECTION => "document detection",
                    CheckType.QR_BARCODE => "QR code", _ => "fraud",
                })
                .Distinct().ToList();
            warnings.Add(simulated.Count == 0 ? "No identity has been verified."
                : $"The {string.Join(", ", simulated)} check(s) were performed by MOCK services. No identity has been verified.");
        }
        else
        {
            warnings.Add("All checks were performed by MOCK services. No identity has been verified.");
        }
        warnings.AddRange(results.Where(r => r.Status is CheckStatus.WARNING or CheckStatus.FAILED)
            .Select(r => $"{r.CheckType}: {r.Summary}"));
        var progress = JsonSerializer.Deserialize<List<StationProgress>>(session.StationProgressJson, Json) ?? [];
        warnings.AddRange(progress.Where(p => p.Status is StationStatus.MANUAL_REVIEW or StationStatus.FAILED && p.Message is not null)
            .Select(p => $"{p.Key}: {p.Message}"));

        return new KycResultDto(
            session.Id, session.Reference, session.Status, session.Outcome,
            IsDemo: true,
            AllResultsSimulated: results.All(r => r.IsMock),
            Disclaimer,
            session.WorkflowVersionNumber,
            session.DocumentType,
            fields,
            checks.LastOrDefault(c => c.CheckType == CheckType.FACE_MATCH),
            checks.LastOrDefault(c => c.CheckType == CheckType.LIVENESS),
            checks,
            warnings.Distinct().ToList(),
            session.ManualReviewRequired,
            session.CompletedAt,
            session.ReviewStatus,
            ocr);
    }

    // engine plumbing

    private async Task<IReadOnlyList<RequirementOutcome>> RunAutomaticStationsAsync(KycSession session, WorkflowRuntime runtime, CancellationToken ct)
    {
        var outcomes = new List<RequirementOutcome>();
        var scenario = processingOptions.Value.MockScenario.ToUpperInvariant();
        while (runtime.RequiresProcessing)
        {
            if (runtime.CurrentStation == StationKey.VERIFICATION_RESULT)
            {
                // Every assessment is recorded before the gate reads them.
                await assessments.RefreshAsync(session.Id, $"{session.Reference}-ASSESS", ct);
                runtime.FinalizeResult(await approvalGate.BlockersAsync(session.Id, ct));
                break;
            }

            var processor = processors.Single(p => p.Station == runtime.CurrentStation);
            await sessions.SupersedeResultsAsync(session.Id, runtime.CurrentStation, ct);
            var ctx = new StationExecutionContext(session, runtime, LoadEvidenceAsync, scenario, clock,
                (type, token) => GetProcessingEvidenceAsync(session, runtime, type, token))
            {
                RequirementWorkLoader = token => LoadRequirementWorkAsync(session, runtime, token),
                EvidenceReader = async (evidenceId, token) => await storage.ReadAsync(
                    (await sessions.GetEvidenceAsync(session.Id, evidenceId, token))?.StorageKey
                    ?? throw new WorkflowViolationException("EVIDENCE_MISSING", "A document image is missing."), token),
            };
            StepOutcome outcome;
            try
            {
                outcome = await processor.ExecuteAsync(ctx, ct);
            }
            catch (ProcessingUnavailableException ex)
            {
                sessions.AddResults(ctx.Results);
                runtime.RecordProcessingError(ex.Message);
                logger.LogWarning("Processing unavailable for session {Reference} at {Station}", session.Reference, runtime.CurrentStation);
                return outcomes;
            }

            outcomes.AddRange(ctx.RequirementOutcomes);
            sessions.AddResults(ctx.Results);
            switch (outcome)
            {
                case StepOutcome.Passed p: runtime.PassAutomaticStation(p.Message); break;
                case StepOutcome.NeedsReview r: runtime.PassAutomaticStation(r.Reason, manualReviewReason: r.Reason); break;
                case StepOutcome.Failed f:
                    var resolution = runtime.FailAutomaticStation(f.Reason);
                    logger.LogInformation("Session {Reference} station failure resolved as {Resolution}", session.Reference, resolution);
                    break;
            }
        }

        return outcomes;

        async Task<byte[]?> LoadEvidenceAsync(EvidenceType type, CancellationToken token)
        {
            var evidence = await GetProcessingEvidenceAsync(session, runtime, type, token);
            return evidence is null ? null : await storage.ReadAsync(evidence.StorageKey, token);
        }
    }

    private async Task<(KycSession, WorkflowRuntime)> LoadAsync(Guid id, CancellationToken ct)
    {
        var session = await sessions.GetAsync(id, ct) ?? throw new KeyNotFoundException("Session not found.");
        return (session, await LoadRuntimeAsync(db, session, clock, ct));
    }

    /// <summary>Rebuilds the workflow engine for a session from its snapshot and progress JSON.</summary>
    public static WorkflowRuntime LoadRuntime(KycSession session, TimeProvider clock, string? routeDocumentType = null)
    {
        var snapshot = JsonSerializer.Deserialize<WorkflowSnapshot>(session.ConfigurationSnapshotJson, Json)!;
        // A routed snapshot is read through the server-established route (the stored snapshot itself is never changed).
        snapshot = Identification.EffectiveRouteSnapshot.Resolve(snapshot, routeDocumentType);
        var progress = JsonSerializer.Deserialize<List<StationProgress>>(session.StationProgressJson, Json)!;
        var runtime = WorkflowRuntime.Load(snapshot, progress, session.Status, session.CurrentStation, session.Outcome,
            session.ManualReviewRequired, session.StatusMessage, session.StartedAt, session.CompletedAt, clock);
        return runtime;
    }

    private async Task SaveAsync(KycSession session, WorkflowRuntime runtime, CancellationToken ct)
    {
        Apply(session, runtime);
        // Routed: every save checks the row version, so work done on pages that have since been replaced is never committed.
        if (runtime.Snapshot.IsRouted) sessions.TouchSession(session);
        PersistEvents(session, runtime);
        await sessions.SaveChangesAsync(ct);
        await FlushShadowAsync();
        // A terminal automated outcome is a final decision too: destroy the raw material now (the worker retries failures).
        if (session.RawPurgeOnDecision && FinalDecision.IsFinal(session.Outcome))
            await casePurge.TryExecuteAsync(session.Id, SystemActors.Retention, ct);
    }

    /// <summary>
    /// Shadow-mode image quality (Phase 2.6): submits, after the session has been committed, one durable shadow task per front
    /// image assessed in this request. Quick (a few indexed SQL writes), bounded, and incapable of failing the request.
    /// </summary>
    private async Task FlushShadowAsync()
    {
        var items = shadowCapture.Drain();
        if (items.Count == 0) return;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await shadowSubmitter.SubmitAsync(items, budget.Token);
        }
        catch (Exception ex) { logger.LogWarning("Shadow image-quality submission was skipped ({ExceptionType})", ex.GetType().Name); }
    }

    internal static void Apply(KycSession session, WorkflowRuntime runtime)
    {
        session.StationProgressJson = JsonSerializer.Serialize(runtime.Progress, Json);
        session.Status = runtime.Status;
        session.CurrentStation = runtime.CurrentStation;
        session.Outcome = runtime.Outcome;
        session.ManualReviewRequired = runtime.ManualReviewRequired;
        session.StatusMessage = runtime.StatusMessage is { Length: > 256 } m ? m[..256] : runtime.StatusMessage;
        session.ProgressPercent = runtime.ProgressPercent;
        session.StartedAt = runtime.StartedAt;
        session.CompletedAt = runtime.CompletedAt;
        // Routed: the type shown for the case is the route's, never a reading left over from a replaced document.
        if (runtime.Snapshot.IsRouted)
            session.DocumentType = runtime.Snapshot.Requirements is [{ DocumentType: not RequiredDocumentType.ANY_SUPPORTED } route] ? route.DocumentType.ToString() : null;
        // Entering MANUAL_REVIEW (first time or after an information request) puts the session in the review queue.
        if (runtime.Status == SessionStatus.MANUAL_REVIEW) session.ReviewStatus = ReviewStatus.PENDING;
    }

    private int _persistedEventCount;

    private void PersistEvents(KycSession session, WorkflowRuntime runtime)
    {
        var now = clock.GetUtcNow();
        var pending = runtime.NewEvents.Skip(_persistedEventCount).ToList();
        _persistedEventCount = runtime.NewEvents.Count;
        sessions.AddEvents(pending.Select(e => new KycSessionEvent
        {
            KycSessionId = session.Id,
            EventType = e.Type,
            Station = e.Station,
            Message = e.Message.Length > 512 ? e.Message[..512] : e.Message,
            DataJson = e.Data is null ? null : JsonSerializer.Serialize(e.Data, Json),
            OccurredAt = now,
        }));
    }

    private static int AttemptFor(WorkflowRuntime runtime, EvidenceType type)
    {
        var verification = type == EvidenceType.SELFIE ? StationKey.BIOMETRIC_VERIFICATION : StationKey.DOCUMENT_VERIFICATION;
        return runtime[verification].RetriesUsed + runtime.CurrentProgress.RetriesUsed + 1;
    }

    // mapping

    /// <summary>The applicant's view of the session, including whether the server compares document portraits.</summary>
    private SessionStateDto State(KycSession session, WorkflowRuntime runtime) =>
        ToDto(session, runtime, clock.GetUtcNow()) with
        {
            FaceMatchActive = faceMatch.Enabled,
            CaptureTimedOut = !runtime.IsTerminal && runtime.CurrentStation == StationKey.DOCUMENT_CAPTURE && runtime.CaptureTimedOut,
        };

    public static SessionStateDto ToDto(KycSession session, WorkflowRuntime runtime, DateTimeOffset? now = null) => new(
        session.Id,
        session.Reference,
        runtime.Status,
        runtime.Outcome,
        runtime.CurrentStation,
        session.WorkflowVersionId,
        runtime.Snapshot.VersionNumber,
        runtime.Snapshot.WorkflowName,
        runtime.ProgressPercent,
        runtime.IsTerminal,
        runtime.ManualReviewRequired,
        runtime.ExpectedCapture,
        runtime.RequiresProcessing,
        runtime.CurrentDeadline,
        runtime.StatusMessage,
        session.DocumentType,
        runtime.Snapshot.Stations.OrderBy(s => s.Sequence).Select(s =>
        {
            var p = runtime[s.Key];
            return new StationStateDto(s.Key, s.Sequence, s.Title, s.Instructions, s.IsEnabled, p.Status, s.CaptureType,
                s.RequireBackSide, s.OcrEnabled, s.FaceMatchEnabled, s.LivenessEnabled, p.RetriesUsed, s.MaxRetries, s.TimeoutSeconds, p.StartedAt, p.CompletedAt, p.Message);
        }).ToList(),
        session.CreatedAt,
        now ?? DateTimeOffset.UtcNow,
        IsDemo: true,
        session.ReviewStatus,
        runtime.UsesRequirements);

    public static SessionEventDto ToDto(KycSessionEvent e) => new(
        e.Id, e.EventType, e.Station, e.Message,
        e.DataJson is null ? null : JsonDocument.Parse(e.DataJson).RootElement.Clone(),
        e.OccurredAt);

    public static CheckResultDto ToDto(VerificationResult r) =>
        new CheckResultDto(r.CheckType, r.Station, r.IsMock ? CheckStatus.SIMULATED : r.Status, r.Score, r.Threshold, r.Summary, r.IsMock, r.Attempt, r.CreatedAt).WithFaceMatchOutcome(r);

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string NewReference()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var suffix = new string(RandomNumberGenerator.GetItems<char>(alphabet, 6));
        return $"KYC-{clock.GetUtcNow():yyyyMMdd}-{suffix}";
    }
}
