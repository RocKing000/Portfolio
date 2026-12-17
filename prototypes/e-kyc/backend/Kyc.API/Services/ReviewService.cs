using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Auth;
using Kyc.API.Services.Decisions;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Validation;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Kyc.API.Validators;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

public interface IReviewService
{
    Task<PagedResult<ReviewQueueItemDto>> GetQueueAsync(ReviewStatus status, int page, int pageSize, CancellationToken ct, Guid? approverOnly = null);
    Task<ReviewAgeingDto> GetAgeingAsync(CancellationToken ct);
    Task<List<ReviewRecordDto>> GetHistoryAsync(Guid sessionId, CancellationToken ct);
    Task<ReviewContextDto> GetContextAsync(Guid sessionId, AdminActor actor, bool isReviewer, CancellationToken ct);
    Task<ReviewRecordDto> SubmitAsync(Guid sessionId, ReviewActionRequest request, AdminActor actor, bool isReviewer, bool isOperator,
        CancellationToken ct);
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
    AssessmentOrchestrator assessments,
    Assurance.AssuranceMatrix matrix,
    Assurance.IExceptionEligibility eligibility,
    KycDbContext db,
    IOptions<ReviewOptions> reviewOptions,
    TimeProvider clock,
    DocumentCalendar calendar,
    ILogger<ReviewService> logger) : IReviewService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="approverOnly">Set for an approver-only account: only the cases it may see are listed.</param>
    public async Task<PagedResult<ReviewQueueItemDto>> GetQueueAsync(ReviewStatus status, int page, int pageSize, CancellationToken ct,
        Guid? approverOnly = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        List<KycSession> items;
        int total;
        if (approverOnly is { } approverId)
        {
            var visible = await ApproverAuthority.VisibleCasesAsync(db, approverId, ct);
            var mine = db.KycSessions.AsNoTracking().Where(s => s.ReviewStatus == status && visible.Contains(s.Id));
            total = await mine.CountAsync(ct);
            items = await mine.OrderBy(s => s.CompletedAt ?? s.UpdatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        }
        else (items, total) = await reviews.QueueAsync(status, page, pageSize, ct);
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
            && !await OriginalsAvailableAsync(session, await KycSessionService.LoadRuntimeAsync(db, session, clock, ct), ct);
        PendingExceptionDto? pending = null;
        var canSecondApprove = false;
        string? secondApprovalBlocked = null;
        var approverExists = true;
        if (session.ReviewStatus == ReviewStatus.PENDING && log.PendingException is { } request)
        {
            var requester = (await reviews.GetForSessionAsync(sessionId, ct)).LastOrDefault(r => r.Action == ReviewAction.REQUEST_EXCEPTION);
            pending = new(requester?.ReviewerName ?? "", IsSame(request.ActorId, actor.UserId), request.ReasonCategory,
                request.ReviewerComment ?? "", request.EvidenceRefs(), request.OccurredAt, request.EventId);
            var requesterId = Guid.Parse(request.ActorId!);
            var me = actor.UserId is { } id ? await ApproverAuthority.IdentityAsync(db, id, ct) : null;
            var refusal = ApproverAuthority.Refusal(me, requesterId, await ApproverAuthority.RequesterAsync(db, requesterId, ct));
            canSecondApprove = refusal is null;
            secondApprovalBlocked = refusal?.Message;
            approverExists = await ApproverAuthority.AnyEligibleAsync(db, requesterId, ct);
        }
        var listed = await NamedAsync(sessionId, blockers, ct);
        return new(log.State, isReviewer, blockers.Count > 0, listed,
            pending, GateBlockers.Glossary, log.Events.Select(e => e.ToContract()).ToList(),
            unavailable ? OriginalsUnavailable : null, canSecondApprove, secondApprovalBlocked, approverExists, listed.Where(b => !b.ExceptionPermitted).Select(b => b.Id).ToList(),
            ExceptionOf(log));
    }

    /// <summary>The gate's codes, with one entry per document field or rule where the code covers several.</summary>
    private async Task<IReadOnlyList<ReviewBlockerDto>> NamedAsync(Guid sessionId, IReadOnlyList<string> codes, CancellationToken ct)
    {
        var findings = codes.Count > 0 && await CaseFacts.LoadAsync(db, sessionId, ct) is { } facts
            ? DetailValidation.Findings(DetailValidation.For(facts, calendar.Today())) : [];
        return codes.Select(GateBlockers.Describe).SelectMany(b =>
        {
            var own = findings.Where(f => f.Code == b.Code).Select(f => new ReviewBlockerDto(b.Code, b.Outcome, b.Explanation,
                $"{b.Code}:{f.RequirementKey}:{f.Subject}",
                $"{f.RequirementKey} / {f.Label}: {f.Reason}; rules {DetailValidation.Ruleset}",
                eligibility.Permits(f) && !matrix.NonWaivableBlockers.Contains(b.Code))).ToList();
            // A code with nothing specific behind it cannot be classified, so it takes no exception.
            return own.Count > 0 ? own : [new ReviewBlockerDto(b.Code, b.Outcome, b.Explanation, b.Code,
                ExceptionPermitted: eligibility.Permits(null) && !matrix.NonWaivableBlockers.Contains(b.Code))];
        }).ToList();
    }

    private static ExceptionRecordDto? ExceptionOf(DecisionLog log)
    {
        if (log.Events.LastOrDefault(e => e.EventType == EventType.EXCEPTION_REQUESTED) is not { } request) return null;
        var step = log.Events.LastOrDefault(e => e.ExceptionId == request.EventId
            && e.EventType is EventType.EXCEPTION_APPROVED or EventType.EXCEPTION_REFUSED or EventType.EXCEPTION_CANCELLED);
        return new(step?.EventType switch
        {
            EventType.EXCEPTION_APPROVED => "APPROVED",
            EventType.EXCEPTION_REFUSED => "REFUSED",
            EventType.EXCEPTION_CANCELLED => "CANCELLED",
            _ => "REQUESTED",
        }, ScopeOf(log, request.EventId).Select(e => new ReviewBlockerDto(e.CheckType!, e.Outcome ?? CheckOutcome.INCONCLUSIVE,
            e.Explanation, e.EventId.ToString())).ToList());
    }

    private static IEnumerable<DecisionEventRecord> ScopeOf(DecisionLog log, Guid exceptionId) =>
        log.Events.Where(e => e.ActorType == ActorType.SYSTEM && e.ExceptionId == exceptionId && e.CheckType != null);

    public async Task<ReviewRecordDto> SubmitAsync(Guid sessionId, ReviewActionRequest request, AdminActor actor, bool isReviewer, bool isOperator,
        CancellationToken ct)
    {
        Validate(request);
        await EnsureNoCaseValuesAsync(sessionId, request, ct);
        var action = request.Action;
        // The session (and with it its row version) is read before the events: a request that loses a race fails on save.
        var session = await sessions.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        var runtime = await KycSessionService.LoadRuntimeAsync(db, session, clock, ct);
        var history = await reviews.GetForSessionAsync(sessionId, ct);
        var now = clock.GetUtcNow();
        var log = await DecisionLog.LoadAsync(db, session, now, ct);
        var (statusBefore, outcomeBefore, stateBefore) = (session.Status, session.Outcome, log.State);

        // Deny by default: an account that cannot be established in the database does nothing.
        var identity = actor.UserId is { } userId ? await ApproverAuthority.IdentityAsync(db, userId, ct) : null;
        var secondApproval = action is ReviewAction.APPROVE_EXCEPTION or ReviewAction.REFUSE_EXCEPTION;
        var permitted = identity is not null && action switch
        {
            // The second approval rests on its own authority; being an Administrator does not give it.
            ReviewAction.APPROVE_EXCEPTION or ReviewAction.REFUSE_EXCEPTION => identity.IsApprover,
            ReviewAction.COMMENT => true,
            ReviewAction.RECOMMEND_APPROVAL or ReviewAction.RECOMMEND_REJECTION => isReviewer || isOperator,
            _ => isReviewer,
        };
        if (!permitted)
        {
            var code = secondApproval ? ApproverAuthority.NotApprover : "REVIEWER_REQUIRED";
            await RecordRefusalAsync(session, actor, action, code, ct);
            throw new UnauthorizedAccessException("This account does not hold the authority for that action.");
        }
        var actorId = identity!.UserId;
        if (!isReviewer && !isOperator && !(await ApproverAuthority.VisibleCasesAsync(db, actorId, ct)).Contains(sessionId))
        {
            await RecordRefusalAsync(session, actor, action, "CASE_NOT_AWAITING_SECOND_APPROVAL", ct);
            throw new UnauthorizedAccessException("This account does not hold the authority for that case.");
        }

        if (action != ReviewAction.COMMENT && session.ReviewStatus != ReviewStatus.PENDING)
            throw new WorkflowViolationException("NOT_AWAITING_REVIEW", $"The session is not awaiting a review decision (review status {session.ReviewStatus}).");

        if (action == ReviewAction.REQUEST_INFO && !reviewOptions.Value.AllowRequestInfo)
            throw new WorkflowViolationException("REQUEST_INFO_DISABLED", "A review ends with Approve or Reject.");

        var pending = log.PendingException;
        if (pending is not null && action is ReviewAction.APPROVE or ReviewAction.REQUEST_EXCEPTION or ReviewAction.REQUEST_INFO)
            throw new WorkflowViolationException("EXCEPTION_PENDING",
                "An exceptional approval is awaiting a second approver: withdraw it, have it refused, or reject the case.");
        if ((secondApproval || action == ReviewAction.CANCEL_EXCEPTION) && pending is null)
            throw new WorkflowViolationException("NO_EXCEPTION_PENDING", "No exceptional approval is awaiting a second approver.");
        if (action == ReviewAction.CANCEL_EXCEPTION && !IsSame(pending!.ActorId, actorId))
        {
            await RecordRefusalAsync(session, actor, action, "NOT_THE_REQUESTER", ct);
            throw new WorkflowViolationException("NOT_THE_REQUESTER", "Only the person who made the request can withdraw it.");
        }
        StaffIdentity? requester = null;
        if (secondApproval)
        {
            var requesterId = Guid.Parse(pending!.ActorId!);
            requester = await ApproverAuthority.RequesterAsync(db, requesterId, ct);
            if (ApproverAuthority.Refusal(identity, requesterId, requester) is { } refusal)
            {
                await RecordRefusalAsync(session, actor, action, refusal.Code, ct);
                throw new WorkflowViolationException(refusal.Code, refusal.Message);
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
        {
            // A case that reached review without passing the result station has nothing recorded yet.
            if (!await db.AssessmentRecords.AnyAsync(a => a.KycSessionId == sessionId, ct))
                await assessments.RefreshAsync(sessionId, $"{session.Reference}-REVIEW", ct);
            blockers = await approvalGate.BlockersAsync(sessionId, ct);
        }
        // The second approver confirms the request as it was made: a check that has stopped passing since needs a new one.
        var named = await NamedAsync(sessionId, blockers, ct);
        if (action == ReviewAction.APPROVE_EXCEPTION)
        {
            var scope = ScopeOf(log, pending!.EventId).ToList();
            // Images other than those the request was made on, cited or not, end it.
            if (!(await HeldImagesAsync(sessionId, ct)).SetEquals(scope.SelectMany(e => e.EvidenceRefs()).Select(Guid.Parse)))
            {
                await RecordRefusalAsync(session, actor, action, "EXCEPTION_EVIDENCE_SUPERSEDED", ct);
                throw new WorkflowViolationException("EXCEPTION_EVIDENCE_SUPERSEDED",
                    "The case no longer holds the images the request was made on. Refuse the request and make a new one.");
            }
            var excepted = scope.Select(e => (e.CheckType, e.Explanation)).ToHashSet();
            if (named.Any(b => !excepted.Contains((b.Code, DecisionLog.ExplanationOf(b)))))
            {
                await RecordRefusalAsync(session, actor, action, "EXCEPTION_CHECKS_CHANGED", ct);
                throw new WorkflowViolationException("EXCEPTION_CHECKS_CHANGED",
                    "A check the request does not cover is not passing. Refuse the request and make a new one.");
            }
        }
        if (action == ReviewAction.APPROVE && blockers.Count > 0)
        {
            await RecordRefusalAsync(session, actor, action, "EXCEPTION_REQUIRED", ct);
            throw new WorkflowViolationException("EXCEPTION_REQUIRED",
                "Mandatory checks have not passed. Request an exceptional approval; a second person has to approve it.");
        }
        if (action == ReviewAction.REQUEST_EXCEPTION && blockers.Count == 0)
            throw new WorkflowViolationException("EXCEPTION_NOT_REQUIRED", "Nothing blocks this approval: approve it directly.");
        // AD-11, judged on what blocks now, at the request and again at the second approval. One such blocker refuses the whole
        // action: nothing is dropped from it and approved.
        if (action is ReviewAction.REQUEST_EXCEPTION or ReviewAction.APPROVE_EXCEPTION && named.Any(b => !b.ExceptionPermitted))
        {
            await RecordRefusalAsync(session, actor, action, "NON_WAIVABLE_CONTROL", ct);
            throw new WorkflowViolationException("NON_WAIVABLE_CONTROL", "Controls that take no exception have not passed: "
                + $"{string.Join(", ", named.Where(b => !b.ExceptionPermitted).Select(b => b.Id))}. This case cannot be approved by exception.");
        }

        // Nothing is excepted by implication: each blocker is named, or the case stays blocked.
        if (action == ReviewAction.REQUEST_EXCEPTION)
        {
            var asked = (request.ExceptedBlockers ?? []).ToHashSet(StringComparer.Ordinal);
            var unnamed = named.Where(b => !asked.Contains(b.Id)).Select(b => b.Id).ToList();
            var unknown = asked.Where(id => named.All(b => b.Id != id)).ToList();
            if (unnamed.Count > 0 || unknown.Count > 0)
            {
                var code = unnamed.Count > 0 ? "EXCEPTION_SCOPE_INCOMPLETE" : "EXCEPTION_SCOPE_UNKNOWN";
                await RecordRefusalAsync(session, actor, action, code, ct);
                throw new WorkflowViolationException(code, unnamed.Count > 0
                    ? $"The case would remain blocked by checks the request does not name: {string.Join(", ", unnamed)}."
                    : "The request names a check that is not blocking this case. Reload the case.");
            }
        }
        var heldAtRequest = action == ReviewAction.REQUEST_EXCEPTION ? await HeldImagesAsync(sessionId, ct) : null;

        var comment = request.Comment.Trim();
        var actorType = isReviewer ? ActorType.REVIEWER : isOperator ? ActorType.OPERATOR : ActorType.SECOND_APPROVER;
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
                    // Routed: the check results and comparisons made from those pages stop being current with them.
                    if (runtime.Snapshot.IsRouted)
                        foreach (var requirement in runtime.Snapshot.Requirements!)
                            await Identification.RouteSupersession.SupersedeDerivedAsync(db, session.Id, requirement.Key, ct);
                }
                break;
            default:
                // Notes, recommendations and exception steps change no station. Recorded on the timeline without the (internal) text.
                runtime.RecordActivity(KycEventType.REVIEW_COMMENTED, action switch
                {
                    ReviewAction.RECOMMEND_APPROVAL => $"{actor.UserName} recommended approval",
                    ReviewAction.RECOMMEND_REJECTION => $"{actor.UserName} recommended rejection",
                    ReviewAction.REQUEST_EXCEPTION => $"Reviewer {actor.UserName} requested an exceptional approval; a second approver is required",
                    ReviewAction.REFUSE_EXCEPTION => $"Second approver {actor.UserName} refused the exceptional approval",
                    ReviewAction.CANCEL_EXCEPTION => $"Reviewer {actor.UserName} withdrew the exceptional approval request",
                    _ => $"{actor.UserName} added a comment",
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

        AppendDecisionEvents(log, request, actorId, actorType, stateBefore, pending, refs, named, heldAtRequest);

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
            new { status = statusBefore, outcome = outcomeBefore, caseState = stateBefore },
            new
            {
                status = session.Status, outcome = session.Outcome, reviewStatus = session.ReviewStatus, caseState = log.State,
                recordId = record.Id, request.RecaptureTarget, request.ReasonCategory, blockers, policyVersion = ReviewPolicy.Version,
                // Both people of a second approval, by account and by staff reference.
                exception = secondApproval ? new
                {
                    exceptionId = pending!.EventId, requesterUserId = requester!.UserId, requesterPersonReference = requester.PersonReference,
                    approverUserId = actorId, approverPersonReference = identity.PersonReference,
                } : null,
            });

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
        CaseState before, DecisionEventRecord? pending, IReadOnlyList<Guid> refs, IReadOnlyList<ReviewBlockerDto> named,
        IReadOnlyCollection<Guid>? held)
    {
        var comment = request.Comment.Trim();
        var category = request.ReasonCategory;
        Guid? opened = request.Action == ReviewAction.REQUEST_EXCEPTION ? Guid.NewGuid() : null;
        log.AddBlockers(named, opened, held);
        var blockers = named.Select(b => b.Code).Distinct().ToList();
        var failed = blockers.Count == 0 ? "" : $" Not passed: {string.Join(", ", blockers)}.";
        var exceptionId = pending?.EventId;
        // A rejection ends an open request; that is recorded, not left implied.
        if (request.Action == ReviewAction.REJECT && pending is not null)
            log.Add(EventType.EXCEPTION_CANCELLED, actorType, actorId, "The exceptional approval request ended because the case was rejected.",
                before, CaseState.AWAITING_REVIEW, exceptionId: exceptionId);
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
                    before, CaseState.AWAITING_SECOND_APPROVAL, comment, category, refs, opensException: true, eventId0: opened);
                break;
            case ReviewAction.CANCEL_EXCEPTION:
                log.Add(EventType.EXCEPTION_CANCELLED, actorType, actorId, "The requester withdrew the exceptional approval request.",
                    before, CaseState.AWAITING_REVIEW, comment, pending!.ReasonCategory, exceptionId: exceptionId);
                break;
            case ReviewAction.REFUSE_EXCEPTION:
                log.Add(EventType.EXCEPTION_REFUSED, ActorType.SECOND_APPROVER, actorId, "The second approver refused the exceptional approval.",
                    before, CaseState.AWAITING_REVIEW, comment, pending!.ReasonCategory, refs, secondApproverId: actorId, exceptionId: exceptionId);
                break;
            case ReviewAction.APPROVE_EXCEPTION:
                log.Add(EventType.EXCEPTION_APPROVED, ActorType.SECOND_APPROVER, actorId, "The second approver approved the exception. It does not turn a check into a pass or show that a document is genuine." + failed,
                    before, before, comment, pending!.ReasonCategory, refs, secondApproverId: actorId, exceptionId: exceptionId);
                // The decision is the requester's, confirmed by the second approver.
                log.Add(EventType.DECISION, ActorType.REVIEWER, Guid.Parse(pending.ActorId!), "Approved by exception." + failed,
                    before, CaseState.APPROVED, pending.ReviewerComment, pending.ReasonCategory,
                    pending.EvidenceRefs().Select(Guid.Parse).Union(refs).ToList(), secondApproverId: actorId,
                    exceptionId: exceptionId);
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
    private async Task<HashSet<Guid>> HeldImagesAsync(Guid sessionId, CancellationToken ct)
    {
        var images = await db.CapturedEvidence.AsNoTracking()
            .Where(e => e.KycSessionId == sessionId && e.IsCurrent && e.DeletedAt == null
                && (e.RequirementKey == null
                    || db.SessionRequirementProgress.Any(p => p.KycSessionId == sessionId && p.CurrentEvidenceId == e.Id)))
            .Select(e => new { e.Id, e.RequirementKey }).ToListAsync(ct);
        var held = images.Select(e => e.Id).ToHashSet();
        foreach (var key in await db.RouteSelections.Where(s => s.KycSessionId == sessionId).Select(s => s.RequirementKey).Distinct().ToListAsync(ct))
        {
            var route = await Identification.EffectiveRoute.LoadAsync(db, sessionId, key, ct);
            var counts = route.HeldPages.Values.Select(e => e.Id).ToHashSet();
            held.ExceptWith(images.Where(e => e.RequirementKey == key && !counts.Contains(e.Id)).Select(e => e.Id));
        }
        return held;
    }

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
        // F1: a requirement that was routed by identification is held by the pages of its effective route, never by the snapshot's
        // own side list (an intake-only Aadhaar or passport would otherwise pass on its single generic page).
        var routed = new Dictionary<string, Identification.EffectiveRouteState>();
        foreach (var r in snapshot.Requirements!.Where(r => r.IsRequired))
        {
            var effective = await Identification.EffectiveRoute.LoadAsync(db, session.Id, r.Key, ct);
            if (snapshot.IsRouted || effective.HasRoute || effective.HasNeutralIntakeOnly || await db.IdentificationAttempts.AnyAsync(a => a.KycSessionId == session.Id && a.RequirementKey == r.Key, ct))
                routed[r.Key] = effective;
        }
        bool Held(RequirementSnapshot r) => routed.TryGetValue(r.Key, out var effective)
            ? effective.Complete && effective.HeldPages.Values.All(e => ids.Contains(e.Id))
            : r.Sides.Where(s => s.IsRequired).All(s => rows.Any(x =>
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

    private async Task EnsureNoCaseValuesAsync(Guid sessionId, ReviewActionRequest request, CancellationToken ct)
    {
        var values = await CaseMinimisation.ReadValuesAsync(db, sessionId, ct);
        var errors = new Dictionary<string, string[]>();
        if (ReviewPolicy.RepeatsCaseValue(request.Comment ?? "", values)) errors["comment"] = [ReviewPolicy.CaseValueError];
        if (ReviewPolicy.RepeatsCaseValue(request.ApplicantMessage ?? "", values)) errors["applicantMessage"] = [ReviewPolicy.CaseValueError];
        if (errors.Count > 0) throw new RequestValidationException("The review action is invalid.", errors);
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
        if (r.ExceptedBlockers is not null && r.Action != ReviewAction.REQUEST_EXCEPTION)
            errors["exceptedBlockers"] = ["Only an exception request names blockers."];
        else if (r.ExceptedBlockers is { Count: > 200 })
            errors["exceptedBlockers"] = ["Too many blockers."];
        if (errors.Count > 0) throw new RequestValidationException("The review action is invalid.", errors);
    }

    /// <summary>Round 1 initially; each information request starts a new round.</summary>
    private static int RoundOf(List<ReviewRecord> history) => 1 + history.Count(h => h.Action == ReviewAction.REQUEST_INFO);

    public static ReviewRecordDto ToDto(ReviewRecord r) => new(
        r.Id, r.Round, r.Action, r.RecaptureTarget, r.Comment, r.ApplicantMessage, r.ReviewerName,
        r.StatusBefore, r.StatusAfter, r.OutcomeBefore, r.OutcomeAfter, r.CreatedAt);
}
