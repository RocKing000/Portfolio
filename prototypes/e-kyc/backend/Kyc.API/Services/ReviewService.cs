using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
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
    Task<ReviewRecordDto> SubmitAsync(Guid sessionId, ReviewActionRequest request, AdminActor actor, CancellationToken ct);
}

/// <summary>
/// Manual review of sessions flagged by the workflow. Every action is stored as an append-only
/// <see cref="ReviewRecord"/>, mirrored in the session timeline and the admin audit log.
/// Approval never turns a mock result into an identity verification: outcomes stay demo outcomes.
/// </summary>
public sealed class ReviewService(
    IKycSessionRepository sessions,
    IReviewRepository reviews,
    IAuditService audit,
    IDocumentOcrService documentOcr,
    CasePurgeService casePurge,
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
                waiting ? Math.Max(0, (long)(now - since).TotalMinutes) : 0, waiting ? AgeState(now - since, reviewOptions.Value) : "NOT_WAITING"));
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

    public async Task<ReviewRecordDto> SubmitAsync(Guid sessionId, ReviewActionRequest request, AdminActor actor, CancellationToken ct)
    {
        Validate(request);
        var session = await sessions.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        var runtime = KycSessionService.LoadRuntime(session, clock);
        var history = await reviews.GetForSessionAsync(sessionId, ct);
        var (statusBefore, outcomeBefore) = (session.Status, session.Outcome);

        if (request.Action != ReviewAction.COMMENT && session.ReviewStatus != ReviewStatus.PENDING)
            throw new WorkflowViolationException("NOT_AWAITING_REVIEW", $"The session is not awaiting a review decision (review status {session.ReviewStatus}).");

        if (request.Action == ReviewAction.REQUEST_INFO && !reviewOptions.Value.AllowRequestInfo)
            throw new WorkflowViolationException("REQUEST_INFO_DISABLED", "A review ends with Approve or Reject.");

        // Rule R1: an expired (or unresolved) driving licence can never be approved. Checked before any change is staged.
        if (request.Action == ReviewAction.APPROVE)
        {
            await documentOcr.EnsureApprovableAsync(sessionId, actor, ct);
            await EnsureNoUnreadLicenceAsync(session, runtime, actor, ct);
        }

        var comment = request.Comment.Trim();
        switch (request.Action)
        {
            case ReviewAction.APPROVE:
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
            case ReviewAction.COMMENT:
                // A note only; no workflow change. Recorded on the timeline without the (internal) comment text.
                runtime.RecordActivity(KycEventType.REVIEW_COMMENTED, $"Reviewer {actor.UserName} added a comment");
                break;
        }

        KycSessionService.Apply(session, runtime);
        session.ReviewStatus = request.Action switch
        {
            ReviewAction.APPROVE => ReviewStatus.APPROVED,
            ReviewAction.REJECT => ReviewStatus.REJECTED,
            ReviewAction.REQUEST_INFO => ReviewStatus.INFO_REQUESTED,
            _ => session.ReviewStatus,
        };

        var now = clock.GetUtcNow();
        sessions.AddEvents(runtime.NewEvents.Select(e => new KycSessionEvent
        {
            KycSessionId = session.Id,
            EventType = e.Type,
            Station = e.Station,
            Message = e.Message.Length > 512 ? e.Message[..512] : e.Message,
            DataJson = e.Data is null ? null : JsonSerializer.Serialize(e.Data, Json),
            OccurredAt = now,
        }));

        var record = new ReviewRecord
        {
            Id = Guid.NewGuid(),
            KycSessionId = session.Id,
            Round = RoundOf(history),
            Action = request.Action,
            RecaptureTarget = request.Action == ReviewAction.REQUEST_INFO ? request.RecaptureTarget : null,
            Comment = comment,
            ApplicantMessage = request.Action == ReviewAction.REQUEST_INFO ? request.ApplicantMessage!.Trim() : null,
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
        audit.Record(actor, $"REVIEW_{request.Action}", "KycSession", session.Id.ToString(),
            new { status = statusBefore, outcome = outcomeBefore },
            new { status = session.Status, outcome = session.Outcome, reviewStatus = session.ReviewStatus, recordId = record.Id, request.RecaptureTarget });

        // The biometric evidence the person decided on, as it stood (PAD score and minimum with their versions, comparison outcomes).
        if (request.Action is ReviewAction.APPROVE or ReviewAction.REJECT
            && await BiometricReview.DecisionRecordAsync(db, session.Id, request.Action.ToString(), ct) is { } biometrics)
            audit.Record(actor, "BIOMETRIC_REVIEW_OUTCOME", "KycSession", session.Id.ToString(), null, biometrics);

        // Optimistic concurrency (session RowVersion): two reviewers deciding at once -> one gets 409 CONCURRENT_UPDATE.
        await sessions.SaveChangesAsync(ct);
        logger.LogInformation("Review {Action} on session {Reference} by {Reviewer}", request.Action, session.Reference, actor.UserName);

        if (request.Action is ReviewAction.APPROVE or ReviewAction.REJECT)
        {
            // The decision and the purge requirement are already saved. A failed attempt never undoes them; the worker retries.
            await casePurge.TryExecuteAsync(sessionId, actor, ct);
        }
        return ToDto(record);
    }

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
        if (string.IsNullOrWhiteSpace(r.Comment) || r.Comment.Trim().Length < 3)
            errors["comment"] = ["A reviewer comment of at least 3 characters is required."];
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
