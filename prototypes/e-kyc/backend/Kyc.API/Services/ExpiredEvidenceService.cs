using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

/// <summary>
/// Retention of the images of expired sessions: every image (current and replaced) is deleted
/// <see cref="RetentionOptions.ExpiredSessionRetentionDays"/> days after the session expired, unless a retention hold applies.
/// An expired session is terminal, so nothing can resume it.
/// <para>
/// Success is only recorded for files that were actually deleted. A file that is not there, or cannot be deleted, leaves the
/// record INCOMPLETE with its image row still live: a retention exception that is retried until a person resolves it.
/// </para>
/// Runs only as part of the evidence retention sweep, so <c>Retention:Enabled=false</c> stops it.
/// </summary>
public sealed class ExpiredEvidenceService(
    IServiceScopeFactory scopes,
    IOptions<RetentionOptions> options,
    EvidencePreservation preservation,
    TimeProvider clock,
    ILogger<ExpiredEvidenceService> logger)
{
    public const string Reason = "Retention period elapsed after the session expired";

    public static ExpiredEvidencePurge NewRecord(Guid sessionId, DateTimeOffset expiredAt, RetentionOptions o)
    {
        var due = expiredAt.AddDays(o.ExpiredSessionRetentionDays);
        return new()
        {
            Id = Guid.NewGuid(), KycSessionId = sessionId, ExpiredAt = expiredAt, ScheduledFor = due,
            Status = ExpiredPurgeStatus.SCHEDULED, NextAttemptAt = due,
        };
    }

    /// <summary>Records sessions that expired before records existed, then works everything that is due. Returns images deleted.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        if (preservation.Active) return 0;
        List<Guid> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var unrecorded = await db.KycSessions.AsNoTracking()
                .Where(s => s.Status == SessionStatus.EXPIRED && s.CompletedAt != null
                    && !db.ExpiredEvidencePurges.Any(p => p.KycSessionId == s.Id)
                    && db.CapturedEvidence.Any(e => e.KycSessionId == s.Id && e.DeletedAt == null))
                .OrderBy(s => s.CompletedAt).Select(s => new { s.Id, ExpiredAt = s.CompletedAt!.Value }).Take(200).ToListAsync(ct);
            if (unrecorded.Count > 0)
            {
                db.ExpiredEvidencePurges.AddRange(unrecorded.Select(s => NewRecord(s.Id, s.ExpiredAt, options.Value)));
                await db.SaveChangesAsync(ct);
            }
            var now = clock.GetUtcNow();
            due = await db.ExpiredEvidencePurges.AsNoTracking()
                .Where(p => p.HoldReason == null && p.NextAttemptAt != null && p.NextAttemptAt <= now && p.ScheduledFor <= now
                    && p.KycSession.Status == SessionStatus.EXPIRED)
                .OrderBy(p => p.NextAttemptAt).Select(p => p.KycSessionId).Take(100).ToListAsync(ct);
        }

        var deleted = 0;
        foreach (var id in due)
        {
            try { deleted += await ExecuteAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Nothing was recorded as done, so the next sweep finds it again.
                logger.LogError("Retention of expired session {SessionId} failed ({Error})", id, ex.GetType().Name);
            }
        }
        return deleted;
    }

    private async Task<int> ExecuteAsync(Guid sessionId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IEvidenceStorage>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var ocr = scope.ServiceProvider.GetRequiredService<IDocumentOcrService>();
        var actor = SystemActors.Retention;

        var row = await db.ExpiredEvidencePurges.SingleAsync(p => p.KycSessionId == sessionId, ct);
        var now = clock.GetUtcNow();
        if (row.HoldReason is not null || row.ScheduledFor > now) return 0;

        // The attempt is claimed first: a hold placed at the same moment wins or loses on the row version, never both.
        row.Attempts++;
        row.LastAttemptAt = now;
        row.NextAttemptAt = now + CasePurgeService.RetryDelay(row.Attempts);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return 0; }

        var live = await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId && e.DeletedAt == null).ToListAsync(ct);
        var failures = new List<string>();
        var deletedIds = new List<Guid>();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var missing = 0;
        foreach (var e in live)
        {
            try
            {
                if (!await storage.DeleteAsync(e.StorageKey, ct))
                {
                    // Nothing was there to delete. That is not proof it was deleted: the record stays live and visible.
                    missing++;
                    kept.Add(e.StorageKey);
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add("IMAGE_DELETE_FAILED");
                kept.Add(e.StorageKey);
                logger.LogError("Retention delete of evidence {EvidenceId} failed ({Error})", e.Id, ex.GetType().Name);
                continue;
            }
            e.DeletedAt = now;
            e.DeletedBy = actor.UserName;
            e.DeletionReason = $"{Reason} ({options.Value.ExpiredSessionRetentionDays} days)";
            deletedIds.Add(e.Id);
            audit.Record(actor, "EVIDENCE_PURGED", "CapturedEvidence", e.Id.ToString(), null,
                new { sessionId, e.EvidenceType, reason = "SESSION_EXPIRED", expiredAt = row.ExpiredAt, scheduledFor = row.ScheduledFor });
        }
        if (missing > 0) failures.Add("FILE_MISSING");

        // Files no record points at (an interrupted upload) belong to the session too.
        try
        {
            foreach (var key in await storage.ListSessionKeysAsync(sessionId, ct))
                if (!kept.Contains(key)) await storage.DeleteAsync(key, ct);
            if ((await storage.ListSessionKeysAsync(sessionId, ct)).Any(k => !kept.Contains(k))) failures.Add("FILES_REMAIN");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Add("FILE_DELETE_FAILED");
            logger.LogError("Retention of unreferenced files of session {SessionId} failed ({Error})", sessionId, ex.GetType().Name);
        }

        if (deletedIds.Count > 0)
        {
            await ocr.PurgeForEvidenceAsync(sessionId, deletedIds, actor, ct);
            db.KycSessionEvents.Add(new KycSessionEvent
            {
                KycSessionId = sessionId,
                EventType = KycEventType.EVIDENCE_DELETED,
                Message = $"{deletedIds.Count} image(s) of the expired session purged by the retention policy",
                DataJson = JsonSerializer.Serialize(new { count = deletedIds.Count, by = actor.UserName }),
                OccurredAt = now,
            });
        }

        row.ImagesDeleted += deletedIds.Count;
        var previousFailure = row.LastFailure;
        if (failures.Count == 0)
        {
            row.Status = ExpiredPurgeStatus.COMPLETED;
            row.LastFailure = null;
            row.CompletedAt = now;
            row.NextAttemptAt = null;
            audit.Record(actor, "EXPIRED_PURGE_COMPLETED", "KycSession", sessionId.ToString(), null,
                new { expiredAt = row.ExpiredAt, scheduledFor = row.ScheduledFor, images = row.ImagesDeleted, filesMissing = row.FilesMissing, attempt = row.Attempts });
        }
        else
        {
            row.Status = ExpiredPurgeStatus.INCOMPLETE;
            row.FilesMissing = missing;
            row.LastFailure = string.Join(',', failures.Distinct());
            // Audit the first failure and every change, not every identical retry.
            if (row.LastFailure != previousFailure)
                audit.Record(actor, "EXPIRED_PURGE_INCOMPLETE", "KycSession", sessionId.ToString(), null,
                    new { failures = row.LastFailure, filesMissing = missing, attempt = row.Attempts });
            logger.LogWarning("Retention of expired session {SessionId} is incomplete ({Failures})", sessionId, row.LastFailure);
        }
        await db.SaveChangesAsync(ct);
        return deletedIds.Count;
    }

    // holds and exceptions (administrator)

    /// <summary>Holds are for expired sessions only: they are the images this rule deletes.</summary>
    public async Task<ExpiredPurgeDto> PlaceHoldAsync(Guid sessionId, string reason, AdminActor actor, CancellationToken ct)
    {
        reason = reason?.Trim() ?? "";
        if (reason.Length is < 5 or > 256) throw new RequestValidationException("reason", "A reason of 5 to 256 characters is required.");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var session = await db.KycSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new KeyNotFoundException("Session not found.");
        if (session.Status != SessionStatus.EXPIRED || session.CompletedAt is not { } expiredAt)
            throw new WorkflowViolationException("HOLD_NOT_APPLICABLE", "A retention hold applies to expired sessions only.");

        var row = await db.ExpiredEvidencePurges.SingleOrDefaultAsync(p => p.KycSessionId == sessionId, ct);
        if (row is null) db.ExpiredEvidencePurges.Add(row = NewRecord(sessionId, expiredAt, options.Value));
        if (row.Status == ExpiredPurgeStatus.COMPLETED)
            throw new WorkflowViolationException("HOLD_NOT_APPLICABLE", "The images of this session have already been deleted.");
        row.HoldReason = reason;
        row.HeldBy = actor.UserName;
        row.HeldAt = clock.GetUtcNow();
        audit.Record(actor, "RETENTION_HOLD_PLACED", "KycSession", sessionId.ToString(), null, new { reason });
        await db.SaveChangesAsync(ct);
        return ToDto(row);
    }

    public async Task<ExpiredPurgeDto> LiftHoldAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var row = await db.ExpiredEvidencePurges.SingleOrDefaultAsync(p => p.KycSessionId == sessionId, ct);
        if (row?.HoldReason is null) throw new WorkflowViolationException("NO_HOLD", "This session has no retention hold.");
        audit.Record(actor, "RETENTION_HOLD_LIFTED", "KycSession", sessionId.ToString(), new { row.HoldReason, row.HeldBy }, null);
        row.HoldReason = null;
        row.HeldBy = null;
        row.HeldAt = null;
        await db.SaveChangesAsync(ct);
        return ToDto(row);
    }

    /// <summary>Expired sessions whose deletion did not complete.</summary>
    public async Task<IReadOnlyList<RetentionExceptionDto>> ExceptionsAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var rows = await db.ExpiredEvidencePurges.AsNoTracking().Include(p => p.KycSession)
            .Where(p => p.Status == ExpiredPurgeStatus.INCOMPLETE).OrderBy(p => p.ScheduledFor).Take(200).ToListAsync(ct);
        return rows.Select(p => new RetentionExceptionDto(p.KycSessionId, p.KycSession.Reference, ToDto(p))).ToList();
    }

    public static ExpiredPurgeDto ToDto(ExpiredEvidencePurge p) => new(p.Status.ToString(), p.ExpiredAt, p.ScheduledFor, p.Attempts,
        p.LastAttemptAt, p.NextAttemptAt, p.CompletedAt, p.ImagesDeleted, p.FilesMissing, p.LastFailure, p.HoldReason, p.HeldBy, p.HeldAt);
}
