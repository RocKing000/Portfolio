using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Decisions;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Kyc.API.Validators;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

public interface IReviewService
{
    Task<PagedResult<ReviewQueueItemDto>> GetQueueAsync(ReviewStatus status, int page, int pageSize, CancellationToken ct);
    Task<ReviewAgeingDto> GetAgeingAsync(CancellationToken ct);
    Task<List<ReviewRecordDto>> GetHistoryAsync(Guid sessionId, CancellationToken ct);
    Task<ReviewContextDto> GetContextAsync(Guid sessionId, AdminActor actor, bool isReviewer, CancellationToken ct);
    Task<ReviewRecordDto> SubmitAsync(Guid sessionId, ReviewActionRequest request, AdminActor actor, bool isReviewer, CancellationToken ct);
}

/// <summary>
/// Manual review of sessions flagged by the workflow. Every action is stored as an append-only
/// <see cref="ReviewRecord"/>, mirrored in the session timeline and the admin audit log.
/// Approval never turns a mock result into an identity verification: outcomes stay demo outcomes.
/// Who may do what is <see cref="ReviewPolicy"/>; each action also appends structured decision events. A case with a pending
/// exception request stays PENDING (so queue, holds and retention treat it as undecided); the request is in the events.
/// </summary>
public sealed class ReviewService(
    IKycSessionRepository sessions,
    IReviewRepository reviews,
    IAuditService audit,
    IDocumentOcrService documentOcr,
    CasePurgeService casePurge,
    IAutomatedApprovalGate approvalGate,
    KycDbContext db,
    IOptions<ReviewOptions> reviewOptions,
    TimeProvider clock,
    ILogger<ReviewService> logger) : IReviewService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PagedResult<ReviewQueueItemDto>> GetQueueAsync(ReviewStatus status, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await reviews.QueueAsync(status, page, pageSize, ct);
        var result = new List<ReviewQueueItemDto>(items.Count);
        var now = clock.GetUtcNow();
        var ids = items.Select(s => s.Id).ToList();
        var awaitingSecond = (await db.DecisionEvents.AsNoTracking().Where(e => ids.Contains(e.KycSessionId)).OrderBy(e => e.Id).ToListAsync(ct))
            .GroupBy(e => e.KycSessionId).Where(g => DecisionLog.PendingIn(g) is not null).Select(g => g.Key).ToHashSet();
        foreach (var s in items)
        {
            var history = await reviews.GetForSessionAsync(s.Id, ct);
            var progress = JsonSerializer.Deserialize<List<StationProgress>>(s.StationProgressJson, Json) ?? [];
            var reasons = progress.Where(p => p.Status is StationStatus.MANUAL_REVIEW or StationStatus.FAILED && p.Message is not null)
                .Select(p => $"{p.Key}: {p.Message}").Distinct().ToList();
            var since = WaitingSince(s.CompletedAt, s.UpdatedAt);
            var waiting = s.ReviewStatus == ReviewStatus.PENDING;
            result.Add(new ReviewQueueItemDto(s.Id, s.Reference, s.ReviewStatus, s.Status, s.Outcome, s.WorkflowVersionNumber,
                s.DocumentType, reasons, RoundOf(history), s.CreatedAt, since,
                waiting ? Math.Max(0, (long)(now - since).TotalMinutes) : 0, waiting ? AgeState(now - since, reviewOptions.Value) : "NOT_WAITING",
                waiting && awaitingSecond.Contains(s.Id)));
        }
        return new(result, page, pageSize, total);
    }

    /// <summary>A case waits from when its journey finished, not from the last note a reviewer added.</summary>
    private static DateTimeOffset WaitingSince(DateTimeOffset? completedAt, DateTimeOffset updatedAt) => completedAt ?? updatedAt;

    /// <summary>A threshold that is unset (or not positive) is not applied; none is assumed.</summary>
    public static double? Threshold(double? hours) => hours is > 0 ? hours : null;

    public static string AgeState(TimeSpan waiting, ReviewOptions o)
    {
        if (Threshold(o.EscalationHours) is { } escalate && waiting.TotalHours >= escalate) return "ESCALATED";
        if (Threshold(o.AgeWarningHours) is { } warn && waiting.TotalHours >= warn) return "WARNING";
        return Threshold(o.AgeWarningHours) is null && Threshold(o.EscalationHours) is null ? "NOT_CONFIGURED" : "ON_TIME";
    }

    public async Task<ReviewAgeingDto> GetAgeingAsync(CancellationToken ct)
    {
        var o = reviewOptions.Value;
        var now = clock.GetUtcNow();
        var waiting = (await db.KycSessions.AsNoTracking().Where(s => s.ReviewStatus == ReviewStatus.PENDING)
                .Select(s => new { s.CompletedAt, s.UpdatedAt }).ToListAsync(ct))
            .Select(s => WaitingSince(s.CompletedAt, s.UpdatedAt)).ToList();
        var states = waiting.Select(since => AgeState(now - since, o)).ToList();
        return new(Threshold(o.AgeWarningHours), Threshold(o.EscalationHours), waiting.Count,
            states.Count(x => x == "WARNING"), states.Count(x => x == "ESCALATED"), waiting.Count == 0 ? null : waiting.Min());
    }

    public async Task<List<ReviewRecordDto>> GetHistoryAsync(Guid sessionId, CancellationToken ct)
    {
        _ = await sessions.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        return (await reviews.GetForSessionAsync(sessionId, ct)).Select(ToDto).ToList();
    }

    public async Task<ReviewContextDto> GetContextAsync(Guid sessionId, AdminActor actor, bool isReviewer, CancellationToken ct)
    {
        var session = await sessions.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        var log = await DecisionLog.LoadAsync(db, session, clock.GetUtcNow(), ct);
        IReadOnlyList<string> blockers = session.ReviewStatus == ReviewStatus.PENDING ? await approvalGate.BlockersAsync(sessionId, ct) : [];
        var unavailable = session.ReviewStatus == ReviewStatus.PENDING
            && !await OriginalsAvailableAsync(session, KycSessionService.LoadRuntime(session, clock), ct);
        PendingExceptionDto? pending = null;
        if (session.ReviewStatus == ReviewStatus.PENDING && log.PendingException is { } request)
        {
            var requester = (await reviews.GetForSessionAsync(sessionId, ct)).LastOrDefault(r => r.Action == ReviewAction.REQUEST_EXCEPTION);
            pending = new(requester?.ReviewerName ?? "", IsSame(request.ActorId, actor.UserId), request.ReasonCategory,
                request.ReviewerComment ?? "", request.EvidenceRefs(), request.OccurredAt);
        }
        return new(log.State, isReviewer, blockers.Count > 0,
            blockers.Select(GateBlockers.Describe).Select(b => new ReviewBlockerDto(b.Code, b.Outcome, b.Explanation)).ToList(),
            pending, GateBlockers.Glossary, log.Events.Select(e => e.ToContract()).ToList(),
            unavailable ? OriginalsUnavailable : null);
    }

    public async Task<ReviewRecordDto> SubmitAsync(Guid sessionId, ReviewActionRequest request, AdminActor actor, bool isReviewer, CancellationToken ct)
    {
        Validate(request);
        var action = request.Action;
        // The session (and with it its row version) is read before the events: a request that loses a race fails on save.
        var session = await sessions.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        var runtime = KycSessionService.LoadRuntime(session, clock);
        var history = await reviews.GetForSessionAsync(sessionId, ct);
        var now = clock.GetUtcNow();
        var log = await DecisionLog.LoadAsync(db, session, now, ct);
        var (statusBefore, outcomeBefore, stateBefore) = (session.Status, session.Outcome, log.State);

        if (actor.UserId is not { } actorId || !isReviewer && !ReviewPolicy.IsOperatorAction(action))
        {
            await RecordRefusalAsync(session, actor, action, "REVIEWER_REQUIRED", ct);
            throw new UnauthorizedAccessException("Only a reviewer may decide. An operator may comment and recommend.");
        }

        if (action != ReviewAction.COMMENT && session.ReviewStatus != ReviewStatus.PENDING)
            throw new WorkflowViolationException("NOT_AWAITING_REVIEW", $"The session is not awaiting a review decision (review status {session.ReviewStatus}).");

        if (action == ReviewAction.REQUEST_INFO && !reviewOptions.Value.AllowRequestInfo)
            throw new WorkflowViolationException("REQUEST_INFO_DISABLED", "A review ends with Approve or Reject.");

        var pending = log.PendingException;
        if (pending is not null && action is ReviewAction.APPROVE or ReviewAction.REQUEST_EXCEPTION or ReviewAction.REQUEST_INFO)
            throw new WorkflowViolationException("EXCEPTION_PENDING",
                "An exceptional approval is awaiting a second approver: approve or refuse it, or reject the case.");
        if (action is ReviewAction.APPROVE_EXCEPTION or ReviewAction.REFUSE_EXCEPTION)
        {
            if (pending is null)
                throw new WorkflowViolationException("NO_EXCEPTION_PENDING", "No exceptional approval is awaiting a second approver.");
            if (IsSame(pending.ActorId, actorId))
            {
                await RecordRefusalAsync(session, actor, action, "SECOND_APPROVER_MUST_DIFFER", ct);
                throw new WorkflowViolationException("SECOND_APPROVER_MUST_DIFFER",
                    "The second approver must be a different person from the one who requested the exception.");
            }
        }

        if (request.CorrectsEventId is { } corrected && log.Events.All(e => e.EventId != corrected))
            throw Invalid("correctsEventId", "That decision event does not belong to this case.");

        var approves = action is ReviewAction.APPROVE or ReviewAction.APPROVE_EXCEPTION;
        // Rule R1: an expired (or unresolved) driving licence can never be approved, not even exceptionally.
        if (approves || action == ReviewAction.REQUEST_EXCEPTION)
        {
            await documentOcr.EnsureApprovableAsync(sessionId, actor, ct);
            await EnsureNoUnreadLicenceAsync(session, runtime, actor, ct);
            // Retention can delete the images of a case that is still waiting. It can then only be rejected.
            if (!await OriginalsAvailableAsync(session, runtime, ct))
            {
                await RecordRefusalAsync(session, actor, action, "ORIGINALS_UNAVAILABLE", ct);
                throw new WorkflowViolationException("ORIGINALS_UNAVAILABLE", OriginalsUnavailable);
            }
        }
        var refs = await CheckEvidenceAsync(sessionId, request, ct);
        // The second approver confirms the request as it was made: none of its images may have been replaced since.
        if (action == ReviewAction.APPROVE_EXCEPTION)
        {
            var held = await HeldImagesAsync(sessionId, ct);
            if (pending!.EvidenceRefs().Any(r => !held.Contains(Guid.Parse(r))))
            {
                await RecordRefusalAsync(session, actor, action, "EXCEPTION_EVIDENCE_SUPERSEDED", ct);
                throw new WorkflowViolationException("EXCEPTION_EVIDENCE_SUPERSEDED",
                    "An image the request relies on has been replaced. Refuse the request and make a new one.");
            }
        }

        IReadOnlyList<string> blockers = [];
        if (approves || action is ReviewAction.REQUEST_EXCEPTION or ReviewAction.REJECT)
            blockers = await approvalGate.BlockersAsync(sessionId, ct);
        if (action == ReviewAction.APPROVE && blockers.Count > 0)
        {
            await RecordRefusalAsync(session, actor, action, "EXCEPTION_REQUIRED", ct);
            throw new WorkflowViolationException("EXCEPTION_REQUIRED",
                "Mandatory checks have not passed. Request an exceptional approval; a second person has to approve it.");
        }
        if (action == ReviewAction.REQUEST_EXCEPTION && blockers.Count == 0)
            throw new WorkflowViolationException("EXCEPTION_NOT_REQUIRED", "Nothing blocks this approval: approve it directly.");

        var comment = request.Comment.Trim();
        var actorType = isReviewer ? ActorType.REVIEWER : ActorType.OPERATOR;
        switch (action)
        {
            case ReviewAction.APPROVE:
            case ReviewAction.APPROVE_EXCEPTION:
                runtime.CompleteReview(approved: true, actor.UserName);
                break;
            case ReviewAction.REJECT:
                runtime.CompleteReview(approved: false, actor.UserName);
                break;
            case ReviewAction.REQUEST_INFO:
                runtime.ReopenForRecapture(request.RecaptureTarget!.Value, request.ApplicantMessage!.Trim(), actor.UserName);
                // A document recapture on a requirements session gives every side a fresh attempt allowance.
                if (runtime.UsesRequirements && request.RecaptureTarget == RecaptureTarget.DOCUMENT)
                {
                    KycSessionService.ResetProgressForReviewerRecapture(await sessions.GetProgressAsync(session.Id, ct));
                    // The earlier analyses belong to evidence that is being replaced: they stop being current (nothing is deleted).
                    await documentOcr.SupersedeForRequirementsAsync(session.Id, null, ct);
                }
                break;
            default:
                // Notes, recommendations and exception steps change no station. Recorded on the timeline without the (internal) text.
                runtime.RecordActivity(KycEventType.REVIEW_COMMENTED, action switch
                {
                    ReviewAction.RECOMMEND_APPROVAL => $"{actor.UserName} recommended approval",
                    ReviewAction.RECOMMEND_REJECTION => $"{actor.UserName} recommended rejection",
                    ReviewAction.REQUEST_EXCEPTION => $"Reviewer {actor.UserName} requested an exceptional approval; a second approver is required",
                    ReviewAction.REFUSE_EXCEPTION => $"Reviewer {actor.UserName} refused the exceptional approval",
                    _ => $"Reviewer {actor.UserName} added a comment",
                });
                break;
        }

        KycSessionService.Apply(session, runtime);
        session.ReviewStatus = action switch
        {
            ReviewAction.APPROVE or ReviewAction.APPROVE_EXCEPTION => ReviewStatus.APPROVED,
            ReviewAction.REJECT => ReviewStatus.REJECTED,
            ReviewAction.REQUEST_INFO => ReviewStatus.INFO_REQUESTED,
            _ => session.ReviewStatus,
        };
        // Exception steps and decisions must update the session row even when nothing else on it changes, so that two of
        // them at once cannot both succeed.
        if (!ReviewPolicy.IsOperatorAction(action))
        {
            session.UpdatedAt = now;
            db.Entry(session).Property(s => s.UpdatedAt).IsModified = true;
        }

        sessions.AddEvents(runtime.NewEvents.Select(e => new KycSessionEvent
        {
            KycSessionId = session.Id,
            EventType = e.Type,
            Station = e.Station,
            Message = e.Message.Length > 512 ? e.Message[..512] : e.Message,
            DataJson = e.Data is null ? null : JsonSerializer.Serialize(e.Data, Json),
            OccurredAt = now,
        }));

        AppendDecisionEvents(log, request, actorId, actorType, stateBefore, pending, refs, blockers);

        var record = new ReviewRecord
        {
            Id = Guid.NewGuid(),
            KycSessionId = session.Id,
            Round = RoundOf(history),
            Action = action,
            RecaptureTarget = action == ReviewAction.REQUEST_INFO ? request.RecaptureTarget : null,
            Comment = comment,
            ApplicantMessage = action == ReviewAction.REQUEST_INFO ? request.ApplicantMessage!.Trim() : null,
            ReviewerUserId = actor.UserId,
            ReviewerName = actor.UserName,
            StatusBefore = statusBefore,
            StatusAfter = session.Status,
            OutcomeBefore = outcomeBefore,
            OutcomeAfter = session.Outcome,
            IpAddress = actor.IpAddress,
            CreatedAt = now,
        };
        reviews.Add(record);
        audit.Record(actor, $"REVIEW_{action}", "KycSession", session.Id.ToString(),
            new { status = statusBefore, outcome = outcomeBefore },
            new { status = session.Status, outcome = session.Outcome, reviewStatus = session.ReviewStatus, recordId = record.Id, request.RecaptureTarget, request.ReasonCategory, blockers });

        var final = approves || action == ReviewAction.REJECT;
        // The biometric evidence the person decided on, as it stood (PAD score and minimum with their versions, comparison outcomes).
        if (final && await BiometricReview.DecisionRecordAsync(db, session.Id, approves ? "APPROVE" : "REJECT", ct) is { } biometrics)
            audit.Record(actor, "BIOMETRIC_REVIEW_OUTCOME", "KycSession", session.Id.ToString(), null, biometrics);

        // Optimistic concurrency (session RowVersion): two reviewers deciding at once -> one gets 409 CONCURRENT_UPDATE.
        await sessions.SaveChangesAsync(ct);
        logger.LogInformation("Review {Action} on session {Reference} by {Reviewer}", action, session.Reference, actor.UserName);

        // The decision and the purge requirement are already saved. A failed attempt never undoes them; the worker retries.
        if (final) await casePurge.TryExecuteAsync(sessionId, actor, ct);
        return ToDto(record);
    }

    private static void AppendDecisionEvents(DecisionLog log, ReviewActionRequest request, Guid actorId, ActorType actorType,
        CaseState before, DecisionEventRecord? pending, IReadOnlyList<Guid> refs, IReadOnlyList<string> blockers)
    {
        var comment = request.Comment.Trim();
        var category = request.ReasonCategory;
        log.AddBlockers(blockers);
        var failed = blockers.Count == 0 ? "" : $" Not passed: {string.Join(", ", blockers)}.";
        switch (request.Action)
        {
            case ReviewAction.COMMENT:
                log.Add(request.CorrectsEventId is null ? EventType.CHECK_RECORDED : EventType.CHECK_CORRECTED, actorType, actorId,
                    request.CorrectsEventId is null ? "Findings of a human examination." : "Correction of an earlier entry.",
                    before, before, comment, category, refs, corrects: request.CorrectsEventId, checkType: "HUMAN_EXAMINATION");
                break;
            case ReviewAction.RECOMMEND_APPROVAL:
            case ReviewAction.RECOMMEND_REJECTION:
                log.Add(EventType.RECOMMENDATION, actorType, actorId, request.Action == ReviewAction.RECOMMEND_APPROVAL
                        ? "Recommends approval. This is not a decision." : "Recommends rejection. This is not a decision.",
                    before, before, comment, category, refs);
                break;
            case ReviewAction.REQUEST_EXCEPTION:
                log.Add(EventType.EXCEPTION_REQUESTED, actorType, actorId, "Exceptional approval requested; a second approver is required." + failed,
                    before, CaseState.AWAITING_SECOND_APPROVAL, comment, category, refs);
                break;
            case ReviewAction.REFUSE_EXCEPTION:
                log.Add(EventType.EXCEPTION_REFUSED, ActorType.SECOND_APPROVER, actorId, "The second approver refused the exceptional approval.",
                    before, CaseState.AWAITING_REVIEW, comment, pending!.ReasonCategory, refs, secondApproverId: actorId);
                break;
            case ReviewAction.APPROVE_EXCEPTION:
                log.Add(EventType.EXCEPTION_APPROVED, ActorType.SECOND_APPROVER, actorId, "The second approver approved the exception." + failed,
                    before, before, comment, pending!.ReasonCategory, refs, secondApproverId: actorId);
                // The decision is the requester's, confirmed by the second approver.
                log.Add(EventType.DECISION, ActorType.REVIEWER, Guid.Parse(pending.ActorId!), "Approved by exception." + failed,
                    before, CaseState.APPROVED, pending.ReviewerComment, pending.ReasonCategory,
                    pending.EvidenceRefs().Select(Guid.Parse).Union(refs).ToList(), secondApproverId: actorId);
                break;
            case ReviewAction.APPROVE:
                log.Add(EventType.DECISION, actorType, actorId, "Approved by a reviewer.", before, CaseState.APPROVED, comment, category, refs);
                break;
            case ReviewAction.REJECT:
                log.Add(EventType.DECISION, actorType, actorId, "Rejected by a reviewer.", before, CaseState.REJECTED, comment, category, refs);
                break;
            case ReviewAction.REQUEST_INFO:
                log.Add(EventType.STATE_CHANGED, actorType, actorId, "The applicant was asked to capture again.",
                    before, CaseState.IN_PROGRESS, comment, category, refs);
                break;
        }
    }

    /// <summary>
    /// The images cited must be this case's and still exist. An approval needs at least one, and only images the case still
    /// holds: nobody approves on an image that was replaced.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> CheckEvidenceAsync(Guid sessionId, ReviewActionRequest request, CancellationToken ct)
    {
        var refs = (request.EvidenceRefs ?? []).Distinct().ToList();
        var approval = request.Action is ReviewAction.APPROVE or ReviewAction.REQUEST_EXCEPTION or ReviewAction.APPROVE_EXCEPTION;
        if (approval && refs.Count == 0) throw Invalid("evidenceRefs", "Select the images of this case that you examined.");
        if (refs.Count == 0) return refs;
        var known = approval
            ? await HeldImagesAsync(sessionId, ct)
            : (await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == sessionId && e.DeletedAt == null)
                .Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        if (!refs.All(known.Contains))
            throw Invalid("evidenceRefs", "Every evidence reference must be a current image of this case.");
        return refs;
    }

    /// <summary>Images that still count: current, not deleted and, for a requirement page, the one its requirement holds now.</summary>
    private async Task<HashSet<Guid>> HeldImagesAsync(Guid sessionId, CancellationToken ct) =>
        (await db.CapturedEvidence.AsNoTracking()
            .Where(e => e.KycSessionId == sessionId && e.IsCurrent && e.DeletedAt == null
                && (e.RequirementKey == null
                    || db.SessionRequirementProgress.Any(p => p.KycSessionId == sessionId && p.CurrentEvidenceId == e.Id)))
            .Select(e => e.Id).ToListAsync(ct)).ToHashSet();

    private const string OriginalsUnavailable =
        "The original images this case needs no longer exist, so it cannot be approved. It can be rejected with a reason.";

    /// <summary>
    /// What an approval rests on must still exist: no current image deleted, and the selfie and every mandatory document
    /// page (of an alternative group, one member) still held.
    /// </summary>
    private async Task<bool> OriginalsAvailableAsync(KycSession session, Workflow.WorkflowRuntime runtime, CancellationToken ct)
    {
        var current = await db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == session.Id && e.IsCurrent).ToListAsync(ct);
        if (current.Any(e => e.DeletedAt != null)) return false;
        var snapshot = runtime.Snapshot;
        if (snapshot[StationKey.SELFIE_CAPTURE].IsEnabled && current.All(e => e.EvidenceType != EvidenceType.SELFIE)) return false;
        if (!runtime.UsesRequirements)
            return !snapshot[StationKey.DOCUMENT_CAPTURE].IsEnabled || current.Any(e => e.EvidenceType == EvidenceType.DOCUMENT_FRONT);
        var rows = await sessions.GetProgressAsync(session.Id, ct);
        var ids = current.Select(e => e.Id).ToHashSet();
        bool Held(RequirementSnapshot r) => r.Sides.Where(s => s.IsRequired).All(s => rows.Any(x =>
            x.RequirementKey == r.Key && x.SideKey == s.SideKey && x.CurrentEvidenceId is { } id && ids.Contains(id)));
        return snapshot.Requirements!.Where(r => r.IsRequired).GroupBy(r => r.AlternativeGroup ?? "\n" + r.Key).All(g => g.Any(Held));
    }

    private async Task RecordRefusalAsync(KycSession session, AdminActor actor, ReviewAction action, string code, CancellationToken ct)
    {
        audit.Record(actor, "REVIEW_ACTION_REFUSED", "KycSession", session.Id.ToString(), null, new { action, code });
        await db.SaveChangesAsync(ct);
    }

    private static bool IsSame(string? actorId, Guid? userId) => Guid.TryParse(actorId, out var id) && userId == id;

    private static RequestValidationException Invalid(string field, string message) =>
        new("The review action is invalid.", new Dictionary<string, string[]> { [field] = [message] });

    /// <summary>
    /// A licence that was held for a person was never read, so its expiry is unresolved (rule R1: never approvable), unless an
    /// accepted alternative was verified. A legacy session does not say which document was expected, so this cannot apply to it.
    /// </summary>
    private async Task EnsureNoUnreadLicenceAsync(KycSession session, Workflow.WorkflowRuntime runtime, AdminActor actor, CancellationToken ct)
    {
        if (!runtime.UsesRequirements) return;
        var rows = await sessions.GetProgressAsync(session.Id, ct);
        var requirements = runtime.Snapshot.Requirements!;
        bool Verified(RequirementSnapshot r) => r.Sides.Where(s => s.IsRequired)
            .All(s => rows.Any(x => x.RequirementKey == r.Key && x.SideKey == s.SideKey && Workflow.RequirementEngine.IsDone(x.Status)));
        var unread = requirements.FirstOrDefault(r => r.DocumentType == RequiredDocumentType.DRIVING_LICENSE
            && rows.Any(x => x.RequirementKey == r.Key && x.Status == RequirementSideStatus.MANUAL_REVIEW)
            && !(r.AlternativeGroup is not null && requirements.Any(o => o.Key != r.Key && o.AlternativeGroup == r.AlternativeGroup && Verified(o))));
        if (unread is null) return;
        audit.Record(actor, "REVIEW_APPROVAL_BLOCKED", "KycSession", session.Id.ToString(), null,
            new { code = "LICENCE_EXPIRY_UNRESOLVED", requirementKey = unread.Key });
        await db.SaveChangesAsync(ct);
        throw new WorkflowViolationException("LICENCE_EXPIRY_UNRESOLVED",
            "The driving licence was not read, so its expiry date is not established. It cannot be approved.");
    }

    private static void Validate(ReviewActionRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (r.DocumentExpiryDate is not null)
            errors["documentExpiryDate"] = ["Values read from a document cannot be entered or corrected by hand. Approve or reject with a comment."];
        if (!Enum.IsDefined(r.Action)) errors["action"] = ["Unknown review action."];
        if (ReviewPolicy.RationaleError(r.Action, r.Comment?.Trim() ?? "") is { } rationale)
            errors["comment"] = [rationale];
        if (r.ReasonCategory is { } category && !Enum.IsDefined(category))
            errors["reasonCategory"] = ["Unknown reason category."];
        else if (r.ReasonCategory is null && r.Action is ReviewAction.REJECT or ReviewAction.REQUEST_EXCEPTION)
            errors["reasonCategory"] = ["Choose a reason category."];
        if (r.EvidenceRefs is { Count: > ReviewPolicy.MaxEvidenceRefs })
            errors["evidenceRefs"] = ["Too many evidence references."];
        if (r.CorrectsEventId is not null && r.Action != ReviewAction.COMMENT)
            errors["correctsEventId"] = ["Only a comment can correct an earlier entry."];
        if (r.Action == ReviewAction.REQUEST_INFO)
        {
            if (r.RecaptureTarget is null) errors["recaptureTarget"] = ["Choose what the applicant must capture again (DOCUMENT or SELFIE)."];
            if (string.IsNullOrWhiteSpace(r.ApplicantMessage) || r.ApplicantMessage.Trim().Length < 5)
                errors["applicantMessage"] = ["A message for the applicant (at least 5 characters) is required."];
        }
        if (errors.Count > 0) throw new RequestValidationException("The review action is invalid.", errors);
    }

    /// <summary>Round 1 initially; each information request starts a new round.</summary>
    private static int RoundOf(List<ReviewRecord> history) => 1 + history.Count(h => h.Action == ReviewAction.REQUEST_INFO);

    public static ReviewRecordDto ToDto(ReviewRecord r) => new(
        r.Id, r.Round, r.Action, r.RecaptureTarget, r.Comment, r.ApplicantMessage, r.ReviewerName,
        r.StatusBefore, r.StatusAfter, r.OutcomeBefore, r.OutcomeAfter, r.CreatedAt);
}
