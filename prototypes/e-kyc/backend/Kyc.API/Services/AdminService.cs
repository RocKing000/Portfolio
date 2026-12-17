using System.Security.Cryptography;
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
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

public interface IAdminService
{
    Task<PagedResult<AdminSessionSummaryDto>> GetSessionsAsync(SessionStatus? status, string? search, int page, int pageSize, CancellationToken ct);
    Task<AdminSessionDetailDto> GetSessionAsync(Guid id, bool isAdministrator, CancellationToken ct);
    Task<(byte[] Content, string ContentType)> OpenEvidenceAsync(Guid sessionId, Guid evidenceId, AdminActor actor, CancellationToken ct);
    Task<DeleteEvidenceResponse> DeleteEvidenceAsync(Guid sessionId, DeleteEvidenceRequest request, AdminActor actor, CancellationToken ct);
    Task<PagedResult<AuditLogDto>> GetAuditLogsAsync(string? entityType, int page, int pageSize, CancellationToken ct);
    Task<DashboardDto> GetDashboardAsync(CancellationToken ct);
}

public sealed class AdminService(
    IKycSessionRepository sessions,
    IWorkflowRepository workflows,
    IAuditLogRepository auditLogs,
    IAuditService audit,
    IEvidenceStorage storage,
    IProcessingClient processing,
    IReviewRepository reviews,
    IDocumentOcrService ocr,
    EvidencePreservation preservation,
    IOptions<RetentionOptions> retention,
    KycDbContext db,
    IOptions<SessionExpiryOptions> expiry,
    TimeProvider clock,
    ILogger<AdminService> logger) : IAdminService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PagedResult<AdminSessionSummaryDto>> GetSessionsAsync(SessionStatus? status, string? search, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await sessions.SearchAsync(status, search?.Trim(), page, pageSize, ct);
        var ids = items.Select(s => s.Id).ToList();
        var purges = await db.CasePurges.AsNoTracking().Where(p => ids.Contains(p.KycSessionId))
            .ToDictionaryAsync(p => p.KycSessionId, p => p.Status.ToString(), ct);
        return new(items.Select(s => ToSummary(s, purges.GetValueOrDefault(s.Id))).ToList(), page, pageSize, total);
    }

    public async Task<AdminSessionDetailDto> GetSessionAsync(Guid id, bool isAdministrator, CancellationToken ct)
    {
        var session = await sessions.GetAsync(id, ct) ?? throw new KeyNotFoundException("Session not found.");
        var runtime = await KycSessionService.LoadRuntimeAsync(db, session, clock, ct);

        var current = await sessions.GetResultsAsync(id, currentOnly: true, ct);
        var all = await sessions.GetResultsAsync(id, currentOnly: false, ct);
        var events = await sessions.GetEventsAsync(id, ct);
        var evidence = await sessions.GetEvidenceAsync(id, ct);
        // Lineage of an identified route: which selection each image belongs to, and whether that selection is still in force.
        var selections = await db.RouteSelections.AsNoTracking().Where(s => s.KycSessionId == id).ToListAsync(ct);
        var inForce = selections.GroupBy(s => s.RequirementKey).Select(g => g.MaxBy(s => s.Seq)!.Id).ToHashSet();
        string? Lineage(CapturedEvidence e) => e.EvidenceType == EvidenceType.DOCUMENT_INTAKE ? "INTAKE_ONLY"
            : e.RouteSelectionId is not { } selection ? null
            : !inForce.Contains(selection) ? "SUPERSEDED_ROUTE" : e.IsCurrent ? "CURRENT_ROUTE" : "REPLACED_PAGE";
        var history = await reviews.GetForSessionAsync(id, ct);
        var access = await auditLogs.GetForEntitiesAsync("CapturedEvidence", evidence.Select(e => e.Id.ToString()).ToList(), ct);
        var hold = EvidenceRetentionPolicy.HoldReason(session);
        var purge = await db.CasePurges.AsNoTracking().SingleOrDefaultAsync(p => p.KycSessionId == id, ct);
        var liveImages = evidence.Count(e => e.DeletedAt is null);
        var expiryPurge = await db.ExpiredEvidencePurges.AsNoTracking().SingleOrDefaultAsync(p => p.KycSessionId == id, ct);
        var rawImages = RawImageLifecycle.Evaluate(session, purge, liveImages, retention.Value, clock.GetUtcNow(), expiryPurge);

        return new AdminSessionDetailDto(
            KycSessionService.ToDto(session, runtime, clock.GetUtcNow()),
            KycSessionService.BuildResult(session, current, await ocr.GetCurrentAsync(id, isAdministrator, ct)),
            // Liveness diagnostics stay in the stored audit trail; staff see only the PAD score and minimum.
            events.Select(KycSessionService.ToDto).Select(e => e.EventType == KycEventType.LIVENESS_OUTCOME ? e with { Data = null } : e).ToList(),
            evidence.Select(e => new EvidenceDto(e.Id, e.EvidenceType, e.ContentType, e.SizeBytes, e.Attempt, e.IsCurrent, e.CapturedAt,
                e.DeletedAt, e.DeletedBy, e.DeletionReason, Lineage(e))).ToList(),
            all.Select(KycSessionService.ToDto).ToList(),
            history.Select(ReviewService.ToDto).ToList(),
            access.Select(ToDto).ToList(),
            new EvidenceRetentionDto(hold is not null, hold, EvidenceRetentionPolicy.PurgeAfter(session, retention.Value),
                retention.Value.EvidenceRetentionDays, CanDelete: hold is null && evidence.Any(e => e.DeletedAt is null)),
            purge is null ? null : new CasePurgeDto(purge.Status.ToString(), purge.Trigger.ToString(), purge.RequiredAt, purge.Attempts,
                purge.LastAttemptAt, purge.NextAttemptAt, purge.LastFailure, purge.CompletedAt, purge.ImagesDeleted, purge.ValuesDeleted),
            await BiometricReview.ViewAsync(db, id, ct),
            new RawImageStatusDto(rawImages.ToString(), RawImageLifecycle.IsWarning(rawImages), liveImages),
            expiryPurge is null ? null : ExpiredEvidenceService.ToDto(expiryPurge));
    }

    public async Task<(byte[] Content, string ContentType)> OpenEvidenceAsync(Guid sessionId, Guid evidenceId, AdminActor actor, CancellationToken ct)
    {
        var evidence = (await sessions.GetEvidenceAsync(sessionId, ct)).SingleOrDefault(e => e.Id == evidenceId)
            ?? throw new KeyNotFoundException("Evidence not found.");
        if (evidence.DeletedAt is not null)
        {
            audit.Record(actor, "EVIDENCE_ACCESS_DENIED", "CapturedEvidence", evidence.Id.ToString(), null,
                new { sessionId, evidence.EvidenceType, reason = "deleted" });
            await sessions.SaveChangesAsync(ct);
            throw new EvidenceDeletedException($"This image was deleted on {evidence.DeletedAt:u} ({evidence.DeletionReason}).");
        }

        byte[] content;
        try
        {
            content = await storage.ReadAsync(evidence.StorageKey, ct);
            // Defence in depth on top of AES-GCM: the decrypted bytes must match the hash recorded at capture time.
            if (!Convert.ToHexString(SHA256.HashData(content)).Equals(evidence.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new EvidenceUnavailableException("The evidence does not match its recorded hash.");
        }
        catch (EvidenceUnavailableException ex)
        {
            logger.LogError("Evidence {EvidenceId} of session {SessionId} unavailable: {Reason}", evidence.Id, sessionId, ex.Message);
            audit.Record(actor, "EVIDENCE_ACCESS_FAILED", "CapturedEvidence", evidence.Id.ToString(), null,
                new { sessionId, evidence.EvidenceType, reason = ex.Message });
            await sessions.SaveChangesAsync(ct);
            throw;
        }

        // Access to captured images is itself audited.
        audit.Record(actor, "EVIDENCE_VIEWED", "CapturedEvidence", evidence.Id.ToString(), null,
            new { sessionId, evidence.EvidenceType });
        await sessions.SaveChangesAsync(ct);
        return (content, evidence.ContentType);
    }

    public async Task<DeleteEvidenceResponse> DeleteEvidenceAsync(Guid sessionId, DeleteEvidenceRequest request, AdminActor actor, CancellationToken ct)
    {
        if (preservation.Active)
            throw new WorkflowViolationException("EVIDENCE_PRESERVED", "Images cannot be deleted: evidence preservation is active.");
        var session = await sessions.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException("Session not found.");
        if (EvidenceRetentionPolicy.HoldReason(session) is { } hold)
            throw new WorkflowViolationException("EVIDENCE_ON_HOLD", $"Images cannot be deleted: {hold}.");
        if (await db.ExpiredEvidencePurges.AnyAsync(p => p.KycSessionId == sessionId && p.HoldReason != null, ct))
            throw new WorkflowViolationException("RETENTION_HOLD", "A retention hold applies. Lift it before deleting images.");

        var all = await sessions.GetEvidenceForUpdateAsync(sessionId, ct);
        var targets = all.Where(e => e.DeletedAt is null && (request.EvidenceId is null || e.Id == request.EvidenceId)).ToList();
        if (request.EvidenceId is { } one && all.All(e => e.Id != one)) throw new KeyNotFoundException("Evidence not found.");
        if (targets.Count == 0) return new DeleteEvidenceResponse(0, []);

        var now = clock.GetUtcNow();
        var reason = request.Reason.Trim();
        foreach (var e in targets)
        {
            await storage.DeleteAsync(e.StorageKey, ct);
            e.DeletedAt = now;
            e.DeletedBy = actor.UserName;
            e.DeletionReason = reason;
            audit.Record(actor, "EVIDENCE_DELETED", "CapturedEvidence", e.Id.ToString(), null,
                new { sessionId, e.EvidenceType, reason });
        }
        // Full identifiers read from these images go with them (decision D2: purged with the evidence).
        var purged = await ocr.PurgeForEvidenceAsync(sessionId, targets.Select(e => e.Id).ToList(), actor, ct);
        sessions.AddEvents([new KycSessionEvent
        {
            KycSessionId = sessionId,
            EventType = KycEventType.EVIDENCE_DELETED,
            Message = $"{targets.Count} image(s) deleted by {actor.UserName}",
            DataJson = JsonSerializer.Serialize(new { count = targets.Count, by = actor.UserName, identifiersPurged = purged }, Json),
            OccurredAt = now,
        }]);
        await sessions.SaveChangesAsync(ct);
        logger.LogInformation("{Count} evidence file(s) of session {Reference} deleted by {User}", targets.Count, session.Reference, actor.UserName);
        return new DeleteEvidenceResponse(targets.Count, targets.Select(e => e.Id).ToList());
    }

    public async Task<PagedResult<AuditLogDto>> GetAuditLogsAsync(string? entityType, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var (items, total) = await auditLogs.SearchAsync(entityType, page, pageSize, ct);
        return new(items.Select(ToDto).ToList(), page, pageSize, total);
    }

    private static AuditLogDto ToDto(AdminAuditLog a) => new(a.Id, a.UserName, a.Action, a.EntityType, a.EntityId,
        a.PreviousValue, a.NewValue, a.Timestamp, a.IpAddress);

    public async Task<DashboardDto> GetDashboardAsync(CancellationToken ct)
    {
        var q = sessions.Query();
        var today = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
        var byStatus = await q.GroupBy(s => s.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var byStation = await q.Where(s => s.Status == SessionStatus.IN_PROGRESS || s.Status == SessionStatus.CREATED)
            .GroupBy(s => s.CurrentStation).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var byVersion = await q.GroupBy(s => s.WorkflowVersionNumber).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var total = byStatus.Sum(x => x.Count);
        var todayCount = await q.CountAsync(s => s.CreatedAt >= today, ct);
        var recent = await q.OrderByDescending(s => s.CreatedAt).Take(8).ToListAsync(ct);

        int Count(SessionStatus st) => byStatus.FirstOrDefault(x => x.Key == st)?.Count ?? 0;
        var finished = Count(SessionStatus.COMPLETED) + Count(SessionStatus.MANUAL_REVIEW) + Count(SessionStatus.FAILED);
        // Note: EXPIRED / CANCELLED sessions are abandoned journeys and are excluded from the completion rate.

        var active = await workflows.GetDefaultPublishedAsync(ct);
        var hasDraft = active is not null && await workflows.GetDraftAsync(active.WorkflowDefinitionId, ct) is not null;
        var health = await processing.GetHealthAsync(ct);
        var overdue = clock.GetUtcNow() - RawImageLifecycle.PendingGrace;
        // Failed: an attempt could not delete everything, or none has finished in good time. Pending: still within its time.
        var failedPurges = db.CasePurges.AsNoTracking().Where(p => p.Status == CasePurgeStatus.INCOMPLETE
            || (p.Status == CasePurgeStatus.PENDING && p.RequiredAt < overdue));
        var failedIds = await failedPurges.OrderBy(p => p.RequiredAt).Select(p => p.KycSessionId).Take(8).ToListAsync(ct);
        var failedSessions = await q.Where(s => failedIds.Contains(s.Id)).ToListAsync(ct);

        return new DashboardDto(
            total, todayCount,
            Count(SessionStatus.IN_PROGRESS) + Count(SessionStatus.CREATED),
            Count(SessionStatus.COMPLETED), Count(SessionStatus.MANUAL_REVIEW), Count(SessionStatus.FAILED), Count(SessionStatus.CANCELLED),
            finished == 0 ? 0 : Math.Round(Count(SessionStatus.COMPLETED) * 100.0 / finished, 1),
            byStatus.Select(x => new CountByKey(x.Key.ToString(), x.Count)).ToList(),
            byStation.OrderBy(x => x.Key).Select(x => new CountByKey(x.Key.ToString(), x.Count)).ToList(),
            byVersion.OrderBy(x => x.Key).Select(x => new CountByKey($"v{x.Key}", x.Count)).ToList(),
            active?.VersionNumber ?? 0, hasDraft,
            recent.Select(s => ToSummary(s)).ToList(),
            health is null ? "UNAVAILABLE" : $"{health.Status} ({health.Mode})",
            Count(SessionStatus.EXPIRED),
            await q.CountAsync(s => s.ReviewStatus == ReviewStatus.PENDING, ct),
            await q.CountAsync(s => s.ReviewStatus == ReviewStatus.INFO_REQUESTED, ct),
            retention.Value.EvidenceRetentionDays,
            expiry.Value.IdleTimeoutMinutes,
            await db.CasePurges.CountAsync(p => p.Status == CasePurgeStatus.PENDING && p.RequiredAt >= overdue, ct),
            await failedPurges.CountAsync(ct),
            failedSessions.Select(s => ToSummary(s)).ToList());
    }

    private static AdminSessionSummaryDto ToSummary(KycSession s, string? purgeStatus = null) => new(
        s.Id, s.Reference, s.CreatedAt, s.UpdatedAt, s.CurrentStation, s.Status, s.Outcome, s.ProgressPercent,
        s.ManualReviewRequired, s.WorkflowVersionNumber, s.DocumentType, s.ReviewStatus, purgeStatus);
}
