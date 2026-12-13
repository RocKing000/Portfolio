using Kyc.API.Models;

namespace Kyc.API.Services.Workflow;

public enum FailureResolution { RetryScheduled, ManualReview }

/// <summary>
/// The workflow engine. Pure domain logic over a session's snapshot + progress:
/// it validates transitions, activates stations in their fixed order, applies
/// retry / failure / timeout rules and emits <see cref="WorkflowEvent"/>s.
/// It has no knowledge of the database, HTTP or the processing service.
/// </summary>
public sealed class WorkflowRuntime
{
    private static readonly StationKey[] CaptureStations = [StationKey.SESSION_INITIALIZATION, StationKey.DOCUMENT_CAPTURE, StationKey.SELFIE_CAPTURE];
    private static readonly StationKey[] AutomaticStations = [StationKey.DOCUMENT_VERIFICATION, StationKey.BIOMETRIC_VERIFICATION, StationKey.VERIFICATION_RESULT];

    private readonly TimeProvider _clock;
    private readonly List<WorkflowEvent> _events = [];

    public WorkflowSnapshot Snapshot { get; }
    public IReadOnlyList<StationProgress> Progress { get; }
    public SessionStatus Status { get; private set; }
    public StationKey CurrentStation { get; private set; }
    public VerificationOutcome Outcome { get; private set; }
    public bool ManualReviewRequired { get; private set; }
    public string? StatusMessage { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Events produced since this runtime was loaded (to be persisted by the caller).</summary>
    public IReadOnlyList<WorkflowEvent> NewEvents => _events;

    private WorkflowRuntime(WorkflowSnapshot snapshot, List<StationProgress> progress, TimeProvider clock)
    {
        Snapshot = snapshot;
        Progress = progress;
        _clock = clock;
    }

    // construction

    public static WorkflowRuntime Create(WorkflowSnapshot snapshot, TimeProvider clock)
    {
        if (snapshot.Stations.Count != 6 || snapshot.Stations.Select(s => s.Key).Distinct().Count() != 6)
            throw new InvalidOperationException("A workflow snapshot must contain the six fixed stations.");

        var progress = snapshot.Stations.OrderBy(s => s.Sequence)
            .Select(s => new StationProgress { Key = s.Key }).ToList();
        var rt = new WorkflowRuntime(snapshot, progress, clock)
        {
            Status = SessionStatus.CREATED,
            Outcome = VerificationOutcome.PENDING,
            CurrentStation = StationKey.SESSION_INITIALIZATION,
        };
        rt.Raise(KycEventType.SESSION_CREATED, null, $"Session created with workflow version {snapshot.VersionNumber}",
            new { workflowVersion = snapshot.VersionNumber });
        rt.Activate(StationKey.SESSION_INITIALIZATION);
        rt.StatusMessage = "Allow camera access to begin.";
        return rt;
    }

    public static WorkflowRuntime Load(WorkflowSnapshot snapshot, List<StationProgress> progress, SessionStatus status,
        StationKey current, VerificationOutcome outcome, bool manualReview, string? message,
        DateTimeOffset? startedAt, DateTimeOffset? completedAt, TimeProvider clock) =>
        new(snapshot, progress, clock)
        {
            Status = status, CurrentStation = current, Outcome = outcome, ManualReviewRequired = manualReview,
            StatusMessage = message, StartedAt = startedAt, CompletedAt = completedAt,
        };

    // queries

    public StationProgress this[StationKey key] => Progress.Single(p => p.Key == key);
    public StationSnapshot CurrentConfig => Snapshot[CurrentStation];
    public StationProgress CurrentProgress => this[CurrentStation];

    public bool IsTerminal => Status is SessionStatus.COMPLETED or SessionStatus.FAILED
        or SessionStatus.CANCELLED or SessionStatus.MANUAL_REVIEW or SessionStatus.EXPIRED;

    /// <summary>True when the active station is executed by the server rather than the user.</summary>
    public bool RequiresProcessing => Status == SessionStatus.IN_PROGRESS
        && AutomaticStations.Contains(CurrentStation)
        && CurrentProgress.Status == StationStatus.ACTIVE;

    /// <summary>True when the session's own snapshot carries document requirements (the snapshot alone decides, never a client flag).</summary>
    public bool UsesRequirements => Snapshot.UsesRequirements;

    /// <summary>Requirement-driven document capture is open: the session is running and Document Capture is the active station.</summary>
    public bool DocumentCaptureOpen => Status == SessionStatus.IN_PROGRESS
        && CurrentStation == StationKey.DOCUMENT_CAPTURE && CurrentProgress.Status == StationStatus.ACTIVE;

    /// <summary>The capture the workflow will accept next, or null if none is expected.</summary>
    public EvidenceType? ExpectedCapture
    {
        get
        {
            if (Status != SessionStatus.IN_PROGRESS || CurrentProgress.Status != StationStatus.ACTIVE) return null;
            var p = CurrentProgress;
            return CurrentStation switch
            {
                StationKey.DOCUMENT_CAPTURE when !UsesRequirements && !p.Captured.Contains(EvidenceType.DOCUMENT_FRONT) => EvidenceType.DOCUMENT_FRONT,
                StationKey.DOCUMENT_CAPTURE when !UsesRequirements && CurrentConfig.RequireBackSide && !p.BackNotRequired && !p.Captured.Contains(EvidenceType.DOCUMENT_BACK) => EvidenceType.DOCUMENT_BACK,
                StationKey.SELFIE_CAPTURE when !p.Captured.Contains(EvidenceType.SELFIE) => EvidenceType.SELFIE,
                _ => null,
            };
        }
    }

    public DateTimeOffset? CurrentDeadline =>
        !IsTerminal && CaptureStations.Contains(CurrentStation) && !CurrentProgress.TimedOut && CurrentProgress.StartedAt is { } s && CurrentConfig.TimeoutSeconds > 0
            ? s.AddSeconds(CurrentConfig.TimeoutSeconds)
            : null;

    public int ProgressPercent
    {
        get
        {
            var done = Progress.Count(p => p.Status is StationStatus.COMPLETED or StationStatus.SKIPPED or StationStatus.MANUAL_REVIEW);
            return (int)Math.Round(done * 100.0 / Progress.Count);
        }
    }

    // commands

    /// <summary>Camera is ready: complete Session Initialization and move to the first capture station.</summary>
    public void Start(object? cameraInfo)
    {
        EnsureNotTerminal();
        if (Status != SessionStatus.CREATED || CurrentStation != StationKey.SESSION_INITIALIZATION)
            throw new WorkflowViolationException("SESSION_ALREADY_STARTED", "The session has already been started.");

        var now = _clock.GetUtcNow();
        Status = SessionStatus.IN_PROGRESS;
        StartedAt = now;
        Raise(KycEventType.CAMERA_INITIALIZED, StationKey.SESSION_INITIALIZATION, "Camera initialised by the client", cameraInfo);
        Raise(KycEventType.SESSION_STARTED, StationKey.SESSION_INITIALIZATION, "KYC journey started");
        CompleteCurrent(StationStatus.COMPLETED, "Session initialised");
    }

    /// <summary>Validates that a capture is allowed right now (call before storing the file).</summary>
    public void EnsureCaptureAllowed(EvidenceType type)
    {
        EnsureNotTerminal();
        if (UsesRequirements && CurrentStation == StationKey.DOCUMENT_CAPTURE && type is EvidenceType.DOCUMENT_FRONT or EvidenceType.DOCUMENT_BACK)
            throw new WorkflowViolationException("REQUIREMENT_CAPTURE_REQUIRED",
                "This journey captures documents per requirement. Use the requirement capture endpoint.");
        var expected = ExpectedCapture;
        if (expected is null)
            throw new WorkflowViolationException("CAPTURE_NOT_EXPECTED",
                $"No capture is expected while station {CurrentStation} is {CurrentProgress.Status}.");
        if (expected != type)
            throw new WorkflowViolationException("CAPTURE_OUT_OF_ORDER", $"Expected {expected} but received {type}.");
    }

    /// <summary>Requirement-driven capture is allowed only while Document Capture is active on a requirements session.</summary>
    public void EnsureRequirementCaptureOpen()
    {
        EnsureNotTerminal();
        if (!UsesRequirements)
            throw new WorkflowViolationException("REQUIREMENTS_NOT_ENABLED", "This session does not use document requirements.");
        if (!DocumentCaptureOpen)
            throw new WorkflowViolationException("CAPTURE_NOT_EXPECTED", $"Document capture is not open while station {CurrentStation} is {CurrentProgress.Status}.");
    }

    public void RecordRequirementCapture(string requirementKey, string sideKey, int attempt)
    {
        EnsureRequirementCaptureOpen();
        Raise(KycEventType.REQUIREMENT_SIDE_CAPTURED, CurrentStation, $"{requirementKey} / {sideKey} captured (attempt {attempt})",
            new { requirementKey, sideKey, attempt });
    }

    /// <summary>Every mandatory requirement is satisfied: complete the Document Capture station and activate the next one.</summary>
    public void CompleteDocumentCapture()
    {
        EnsureRequirementCaptureOpen();
        CompleteDocumentStation("All required documents captured");
    }

    private const string HeldMessage = "A person was asked to check the document";

    /// <summary>A station holding something for a person is shown as such, never as completed normally.</summary>
    private void CompleteDocumentStation(string message) => CompleteCurrent(
        CurrentProgress.HeldForReview ? StationStatus.MANUAL_REVIEW : StationStatus.COMPLETED,
        CurrentProgress.HeldForReview ? HeldMessage : message);

    /// <summary>"Ask a person" during document capture: what is captured here is not read automatically and a person decides.</summary>
    public void HoldDocumentForPerson()
    {
        CurrentProgress.HeldForReview = true;
        RequireManualReview(HeldMessage);
    }

    public bool DocumentHeldForReview => this[StationKey.DOCUMENT_CAPTURE].HeldForReview;
    public bool CaptureTimedOut => CurrentProgress.TimedOut;
    public void EnsureNotTimedOut()
    {
        if (CurrentProgress.TimedOut)
            throw new WorkflowViolationException("STATION_TIMED_OUT", "The time limit for this step has passed. Ask a person to continue.");
    }

    /// <summary>The front is a card that needs no back (sessions whose snapshot allows it). A back already captured is unaffected.</summary>
    public void WaiveDocumentBack(string documentType)
    {
        CurrentProgress.BackNotRequired = true;
        Raise(KycEventType.DOCUMENT_BACK_NOT_REQUIRED, CurrentStation, "The back of this document is not required", new { documentType });
    }

    public void RecordCapture(EvidenceType type)
    {
        EnsureCaptureAllowed(type);
        CurrentProgress.Captured.Add(type);
        var eventType = type == EvidenceType.SELFIE ? KycEventType.SELFIE_CAPTURED : KycEventType.DOCUMENT_CAPTURED;
        Raise(eventType, CurrentStation, $"{type} captured", new { evidenceType = type, attempt = CurrentProgress.RetriesUsed + 1 });

        if (ExpectedCapture is null)
        {
            if (CurrentStation == StationKey.DOCUMENT_CAPTURE) CompleteDocumentStation("All required images captured");
            else CompleteCurrent(StationStatus.COMPLETED, "All required images captured");
        }
        else
            StatusMessage = ExpectedCapture == EvidenceType.DOCUMENT_BACK ? "Turn the document over and capture the back." : StatusMessage;
    }

    /// <summary>The session can no longer end without a person's decision. There is no way to clear this.</summary>
    public void RequireManualReview(string reason)
    {
        EnsureNotTerminal();
        ManualReviewRequired = true;
        Raise(KycEventType.MANUAL_REVIEW_REQUIRED, CurrentStation, reason);
    }

    /// <summary>Records an informational event for the active automatic station.</summary>
    public void RecordActivity(KycEventType type, string message, object? data = null) => Raise(type, CurrentStation, message, data);

    /// <summary>Automatic station succeeded. <paramref name="manualReviewReason"/> flags it for review but continues.</summary>
    public void PassAutomaticStation(string message, string? manualReviewReason = null)
    {
        EnsureAutomaticStationActive();
        if (manualReviewReason is not null)
        {
            ManualReviewRequired = true;
            Raise(KycEventType.MANUAL_REVIEW_REQUIRED, CurrentStation, manualReviewReason);
            CompleteCurrent(StationStatus.MANUAL_REVIEW, manualReviewReason);
        }
        else
        {
            CompleteCurrent(StationStatus.COMPLETED, message);
        }
    }

    /// <summary>
    /// Automatic verification failed: schedule a re-capture or, with no retry left, give the case to a person. An automated result
    /// never rejects anyone (D3, D4), so <see cref="FailureAction.FAIL_SESSION"/> in a stored configuration behaves the same way.
    /// </summary>
    public FailureResolution FailAutomaticStation(string reason)
    {
        EnsureAutomaticStationActive();
        var station = CurrentStation;
        var cfg = CurrentConfig;
        var progress = CurrentProgress;

        if (station != StationKey.VERIFICATION_RESULT && progress.RetriesUsed < cfg.MaxRetries)
        {
            progress.RetriesUsed++;
            progress.Status = StationStatus.PENDING;
            progress.StartedAt = null;
            progress.Message = reason;
            var captureStation = station == StationKey.DOCUMENT_VERIFICATION ? StationKey.DOCUMENT_CAPTURE : StationKey.SELFIE_CAPTURE;
            Raise(KycEventType.RETRY_REQUIRED, station,
                $"{reason}. Retry {progress.RetriesUsed} of {cfg.MaxRetries}.",
                new { retry = progress.RetriesUsed, maxRetries = cfg.MaxRetries, returnTo = captureStation });
            Activate(captureStation);
            StatusMessage = $"{reason}. Please capture again (retry {progress.RetriesUsed} of {cfg.MaxRetries}).";
            return FailureResolution.RetryScheduled;
        }

        Raise(KycEventType.STATION_FAILED, station, reason);
        if (station == StationKey.VERIFICATION_RESULT)
        {
            RouteToPerson(reason);
            return FailureResolution.ManualReview;
        }
        if (station == StationKey.DOCUMENT_VERIFICATION)
            Raise(KycEventType.DOCUMENT_UNVERIFIED, station, "The document could not be verified within the permitted attempts",
                new { cause = "VERIFICATION_RETRIES_EXHAUSTED", retriesUsed = progress.RetriesUsed, maxRetries = cfg.MaxRetries, lastReason = reason });
        ManualReviewRequired = true;
        Raise(KycEventType.MANUAL_REVIEW_REQUIRED, station, $"{reason}. Routed to manual review.");
        CompleteCurrent(StationStatus.MANUAL_REVIEW, reason);
        return FailureResolution.ManualReview;
    }

    /// <summary>Final station: derive the overall DEMO outcome. Mock success is never reported as "verified".</summary>
    /// <param name="approvalBlockers">From <see cref="IAutomatedApprovalGate"/>. Anything in it sends the case to a person.</param>
    public void FinalizeResult(IReadOnlyList<string> approvalBlockers)
    {
        EnsureAutomaticStationActive();
        if (CurrentStation != StationKey.VERIFICATION_RESULT)
            throw new WorkflowViolationException("NOT_AT_RESULT_STATION", "The result can only be produced at the final station.");

        var now = _clock.GetUtcNow();
        var cfg = CurrentConfig;
        var progress = CurrentProgress;
        progress.CompletedAt = now;
        CompletedAt = now;

        if (ManualReviewRequired || cfg.AlwaysRequireManualReview || approvalBlockers.Count > 0)
        {
            var reason = ManualReviewRequired ? "One or more checks require manual review"
                : cfg.AlwaysRequireManualReview ? "Workflow policy requires manual review of every session"
                : "Automated approval is not available: a person decides";
            ManualReviewRequired = true;
            progress.Status = StationStatus.MANUAL_REVIEW;
            progress.Message = reason;
            Status = SessionStatus.MANUAL_REVIEW;
            Outcome = VerificationOutcome.MANUAL_REVIEW;
            StatusMessage = "Demo journey finished - pending manual review.";
            Raise(KycEventType.MANUAL_REVIEW_REQUIRED, StationKey.VERIFICATION_RESULT, reason, new { approvalBlockers });
        }
        else
        {
            progress.Status = StationStatus.COMPLETED;
            progress.Message = "All simulated checks passed";
            Status = SessionStatus.COMPLETED;
            Outcome = VerificationOutcome.DEMO_PASSED;
            StatusMessage = "Demo journey finished. Simulated checks passed - this is NOT an identity verification.";
            Raise(KycEventType.KYC_COMPLETED, StationKey.VERIFICATION_RESULT, "Demo KYC journey completed (simulated results)");
        }
    }

    /// <summary>Processing service unavailable: station stays active so the client can retry processing.</summary>
    public void RecordProcessingError(string message)
    {
        StatusMessage = message;
        CurrentProgress.Message = message;
        Raise(KycEventType.PROCESSING_ERROR, CurrentStation, message);
    }

    /// <summary>
    /// Applies the timeout policy to the active user-interaction station. Returns true if state changed. A timeout is never a
    /// decision (D3): with no retry left the case waits for a person, or expires if nothing was ever started.
    /// </summary>
    public bool CheckTimeout()
    {
        var deadline = CurrentDeadline;
        if (deadline is null || _clock.GetUtcNow() <= deadline) return false;

        var cfg = CurrentConfig;
        var progress = CurrentProgress;
        Raise(KycEventType.STATION_TIMEOUT, CurrentStation, $"{cfg.Title} timed out after {cfg.TimeoutSeconds}s");

        if (progress.RetriesUsed < cfg.MaxRetries)
        {
            progress.RetriesUsed++;
            progress.Captured.Clear();
            progress.StartedAt = _clock.GetUtcNow();
            StatusMessage = $"Time limit reached. Please try again (retry {progress.RetriesUsed} of {cfg.MaxRetries}).";
            Raise(KycEventType.RETRY_REQUIRED, CurrentStation, StatusMessage,
                new { retry = progress.RetriesUsed, maxRetries = cfg.MaxRetries, reason = "TIMEOUT" });
            return true;
        }

        // Document capture stays open for one thing only: asking a person. There is no further retry and no new deadline,
        // and the idle and lifetime limits of the session still apply.
        if (CurrentStation == StationKey.DOCUMENT_CAPTURE)
        {
            progress.TimedOut = true;
            StatusMessage = "The time limit for this step has passed. Ask a person to continue.";
            progress.Message = StatusMessage;
            return true;
        }

        // Before the camera started there is nothing for a person to look at.
        if (CurrentStation == StationKey.SESSION_INITIALIZATION)
        {
            Expire($"{cfg.Title} timed out");
            return true;
        }

        progress.TimedOut = true;
        RouteToPerson($"{cfg.Title} timed out");
        return true;
    }

    public void Cancel(string reason)
    {
        EnsureNotTerminal();
        var now = _clock.GetUtcNow();
        CurrentProgress.Status = StationStatus.FAILED;
        CurrentProgress.Message = "Cancelled";
        Status = SessionStatus.CANCELLED;
        Outcome = VerificationOutcome.CANCELLED;
        CompletedAt = now;
        StatusMessage = "Session cancelled.";
        Raise(KycEventType.SESSION_CANCELLED, CurrentStation, reason);
    }

    /// <summary>
    /// Abandoned session: closed by the expiry service. Terminal, like cancellation, and not a decision. A session still waiting
    /// for processing was not abandoned by the applicant (the service failed), so it goes to a person instead (D3).
    /// </summary>
    public void Expire(string reason)
    {
        EnsureNotTerminal();
        if (RequiresProcessing)
        {
            RouteToPerson($"Processing did not complete ({reason.ToLowerInvariant()})");
            return;
        }
        var now = _clock.GetUtcNow();
        if (CurrentProgress.Status is StationStatus.ACTIVE or StationStatus.PENDING)
        {
            CurrentProgress.Status = StationStatus.FAILED;
            CurrentProgress.Message = "Expired";
        }
        Status = SessionStatus.EXPIRED;
        Outcome = VerificationOutcome.EXPIRED;
        CompletedAt = now;
        StatusMessage = "Session expired due to inactivity. Please start a new session.";
        Raise(KycEventType.SESSION_EXPIRED, CurrentStation, reason);
    }

    // manual review

    private void EnsureAwaitingReview()
    {
        if (Status != SessionStatus.MANUAL_REVIEW)
            throw new WorkflowViolationException("NOT_AWAITING_REVIEW", $"The session is {Status} and is not awaiting manual review.");
    }

    /// <summary>A reviewer's final decision. Approval is still a DEMO outcome, never an identity verification.</summary>
    public void CompleteReview(bool approved, string reviewer)
    {
        EnsureAwaitingReview();
        // D4: an interrupted journey has a step that never ran. It can be rejected or reopened, not approved.
        if (approved && Snapshot.Stations.Any(s => s.IsEnabled && s.Key != StationKey.VERIFICATION_RESULT
                && this[s.Key].Status is not (StationStatus.COMPLETED or StationStatus.MANUAL_REVIEW)))
            throw new WorkflowViolationException("REQUIRED_EVIDENCE_MISSING",
                "A required step was never completed, so this case cannot be approved.");
        var result = this[StationKey.VERIFICATION_RESULT];
        result.CompletedAt = _clock.GetUtcNow();
        if (approved)
        {
            Status = SessionStatus.COMPLETED;
            Outcome = VerificationOutcome.REVIEW_APPROVED;
            result.Status = StationStatus.COMPLETED;
            result.Message = "Approved by a reviewer";
            StatusMessage = "Demo journey reviewed and approved. Checks were simulated - this is NOT an identity verification.";
            Raise(KycEventType.REVIEW_APPROVED, StationKey.VERIFICATION_RESULT, $"Approved by reviewer {reviewer}");
        }
        else
        {
            Status = SessionStatus.FAILED;
            Outcome = VerificationOutcome.REVIEW_REJECTED;
            result.Status = StationStatus.FAILED;
            result.Message = "Rejected by a reviewer";
            StatusMessage = "Demo journey reviewed and rejected.";
            Raise(KycEventType.REVIEW_REJECTED, StationKey.VERIFICATION_RESULT, $"Rejected by reviewer {reviewer}");
        }
    }

    /// <summary>
    /// Reviewer requests additional information: re-opens the document or selfie capture station and resets it and
    /// every later station. The session keeps <see cref="ManualReviewRequired"/>, so after the applicant re-captures
    /// it returns to the review queue. The reopened station has no capture deadline (the applicant may return later);
    /// the expiry service bounds how long it may stay open.
    /// </summary>
    public void ReopenForRecapture(RecaptureTarget target, string applicantMessage, string reviewer)
    {
        EnsureAwaitingReview();
        var station = target == RecaptureTarget.DOCUMENT ? StationKey.DOCUMENT_CAPTURE : StationKey.SELFIE_CAPTURE;
        var cfg = Snapshot[station];
        if (!cfg.IsEnabled)
            throw new WorkflowViolationException("STATION_DISABLED", $"{cfg.Title} is disabled in this session's workflow version.");

        foreach (var s in Snapshot.Stations.Where(s => s.Sequence >= cfg.Sequence))
        {
            var p = this[s.Key];
            p.Status = s.IsEnabled ? StationStatus.PENDING : StationStatus.SKIPPED;
            p.RetriesUsed = 0;
            p.Captured.Clear();
            p.StartedAt = null;
            p.CompletedAt = null;
            p.HeldForReview = p.TimedOut = p.BackNotRequired = false;
            p.Message = null;
        }

        Status = SessionStatus.IN_PROGRESS;
        Outcome = VerificationOutcome.PENDING;
        CompletedAt = null;
        ManualReviewRequired = true;
        Raise(KycEventType.REVIEW_INFO_REQUESTED, station, $"Reviewer {reviewer} requested a new {target.ToString().ToLowerInvariant()} capture");
        Activate(station);
        this[station].StartedAt = null; // no capture deadline while waiting for the applicant to return
        Raise(KycEventType.SESSION_REOPENED, station, "Session reopened for additional information");
        StatusMessage = $"A reviewer requested additional information: {applicantMessage}";
    }

    // internals

    private void CompleteCurrent(StationStatus finalStatus, string message)
    {
        var p = CurrentProgress;
        p.Status = finalStatus;
        p.CompletedAt = _clock.GetUtcNow();
        p.Message = message;
        Raise(KycEventType.STATION_COMPLETED, CurrentStation, $"{CurrentConfig.Title}: {message}", new { status = finalStatus });
        ActivateNext();
    }

    private void ActivateNext()
    {
        foreach (var cfg in Snapshot.Stations.Where(s => s.Sequence > CurrentConfig.Sequence).OrderBy(s => s.Sequence))
        {
            if (cfg.IsEnabled)
            {
                Activate(cfg.Key);
                return;
            }
            var skipped = this[cfg.Key];
            skipped.Status = StationStatus.SKIPPED;
            skipped.Message = "Disabled in workflow configuration";
            Raise(KycEventType.STATION_SKIPPED, cfg.Key, $"{cfg.Title} is disabled in this workflow version");
        }
        throw new InvalidOperationException("Workflow has no enabled final station.");
    }

    private void Activate(StationKey key)
    {
        var p = this[key];
        p.Status = StationStatus.ACTIVE;
        p.StartedAt = _clock.GetUtcNow();
        p.CompletedAt = null;
        p.Captured.Clear();
        CurrentStation = key;
        var cfg = Snapshot[key];
        StatusMessage = cfg.Instructions;
        Raise(KycEventType.STATION_ACTIVATED, key, $"{cfg.Title} active");
        if (key == StationKey.DOCUMENT_CAPTURE) Raise(KycEventType.DOCUMENT_CAPTURE_STARTED, key, "Document capture started");
        if (key == StationKey.SELFIE_CAPTURE) Raise(KycEventType.SELFIE_CAPTURE_STARTED, key, "Selfie capture started");
    }

    /// <summary>
    /// A pending exception (D3): the journey stops where it is and waits in the review queue. It is not a decision, so nothing
    /// is deleted. The interrupted step stays marked as not done.
    /// </summary>
    private void RouteToPerson(string reason)
    {
        var now = _clock.GetUtcNow();
        CurrentProgress.Status = StationStatus.FAILED;
        CurrentProgress.Message = reason;
        Raise(KycEventType.MANUAL_REVIEW_REQUIRED, CurrentStation, $"{reason}. Routed to manual review.");
        var result = this[StationKey.VERIFICATION_RESULT];
        result.Status = StationStatus.MANUAL_REVIEW;
        result.CompletedAt = now;
        result.Message = reason;
        CurrentStation = StationKey.VERIFICATION_RESULT;
        ManualReviewRequired = true;
        Status = SessionStatus.MANUAL_REVIEW;
        Outcome = VerificationOutcome.MANUAL_REVIEW;
        CompletedAt = now;
        StatusMessage = $"{reason}. A person will look at your case.";
    }

    private void EnsureNotTerminal()
    {
        if (IsTerminal)
            throw new WorkflowViolationException("SESSION_CLOSED", $"The session is {Status} and can no longer change.");
    }

    private void EnsureAutomaticStationActive()
    {
        EnsureNotTerminal();
        if (!RequiresProcessing)
            throw new WorkflowViolationException("NO_PROCESSING_PENDING", $"Station {CurrentStation} is not awaiting processing.");
    }

    private void Raise(KycEventType type, StationKey? station, string message, object? data = null) =>
        _events.Add(new WorkflowEvent(type, station, message, data));
}

/// <summary>An attempted action is not valid for the session's current workflow state (HTTP 409).</summary>
public sealed class WorkflowViolationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
