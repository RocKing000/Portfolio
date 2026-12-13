using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

/// <summary>Rules deciding whether a session's images may be deleted and when retention purges them.</summary>
public static class EvidenceRetentionPolicy
{
    public static readonly SessionStatus[] Finished =
        [SessionStatus.COMPLETED, SessionStatus.FAILED, SessionStatus.CANCELLED, SessionStatus.EXPIRED];

    /// <summary>Returns the reason images must be kept, or null when they may be deleted.</summary>
    public static string? HoldReason(KycSession s) => s switch
    {
        { Status: SessionStatus.MANUAL_REVIEW } or { ReviewStatus: ReviewStatus.PENDING } => "Awaiting manual review",
        { ReviewStatus: ReviewStatus.INFO_REQUESTED } => "Information requested from the applicant",
        _ when !Finished.Contains(s.Status) => "Session still in progress",
        _ => null,
    };

    /// <summary>An expired session cannot be resumed, so its own period applies whatever its review status says.</summary>
    public static DateTimeOffset? PurgeAfter(KycSession s, RetentionOptions o) =>
        s is { Status: SessionStatus.EXPIRED, CompletedAt: { } expired } ? expired.AddDays(o.ExpiredSessionRetentionDays)
        : HoldReason(s) is null && s.CompletedAt is { } done ? done.AddDays(o.EvidenceRetentionDays) : null;
}

/// <summary>System identity used in audit records written by background jobs.</summary>
public static class SystemActors
{
    public static readonly AdminActor Retention = new(null, "system:retention", null);
    public static readonly AdminActor Expiry = new(null, "system:expiry", null);
    /// <summary>Document expiry decisions taken automatically (OCR reading or re-check against today), rule R1.</summary>
    public static readonly AdminActor DocumentExpiry = new(null, "system:document-expiry", null);
}

/// <summary>Deletes image files whose retention period has elapsed. Metadata rows stay (marked deleted) for audit.</summary>
public sealed class EvidenceRetentionJob(
    KycDbContext db,
    IEvidenceStorage storage,
    IAuditService audit,
    IDocumentOcrService ocr,
    ExpiredEvidenceService expiredSessions,
    EvidencePreservation preservation,
    IOptions<RetentionOptions> options,
    TimeProvider clock,
    ILogger<EvidenceRetentionJob> logger)
{
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (preservation.Active) return 0;
        var o = options.Value;
        var now = clock.GetUtcNow();
        var cutoff = now.AddDays(-o.EvidenceRetentionDays);
        // Null: replaced images are not touched by this sweep.
        var supersededCutoff = o.SupersededEvidenceRetentionDays is { } early ? now.AddDays(-early) : (DateTimeOffset?)null;
        var finished = EvidenceRetentionPolicy.Finished;

        await PurgeMaskedTextAsync(o, now, ct);
        // Expired sessions have their own period, record and exception handling.
        var expired = await expiredSessions.RunDueAsync(ct);

        var due = await db.CapturedEvidence
            .Include(e => e.KycSession)
            .Where(e => e.DeletedAt == null
                && finished.Contains(e.KycSession.Status)
                && e.KycSession.Status != SessionStatus.EXPIRED
                && e.KycSession.ReviewStatus != ReviewStatus.PENDING
                && e.KycSession.ReviewStatus != ReviewStatus.INFO_REQUESTED
                && e.KycSession.CompletedAt != null
                && ((e.IsCurrent && e.KycSession.CompletedAt < cutoff)
                    || (!e.IsCurrent && supersededCutoff != null && e.KycSession.CompletedAt < supersededCutoff)))
            .OrderBy(e => e.CapturedAt)
            .Take(200)
            .ToListAsync(ct);
        if (due.Count == 0) return expired;

        foreach (var e in due)
        {
            var days = e.IsCurrent ? o.EvidenceRetentionDays : o.SupersededEvidenceRetentionDays!.Value;
            await storage.DeleteAsync(e.StorageKey, ct);
            e.DeletedAt = now;
            e.DeletedBy = SystemActors.Retention.UserName;
            e.DeletionReason = $"Retention period elapsed ({days} days after the session finished)";
            audit.Record(SystemActors.Retention, "EVIDENCE_PURGED", "CapturedEvidence", e.Id.ToString(), null,
                new { sessionId = e.KycSessionId, e.EvidenceType, retentionDays = days });
        }
        foreach (var g in due.GroupBy(e => e.KycSessionId))
        {
            await ocr.PurgeForEvidenceAsync(g.Key, g.Select(e => e.Id).ToList(), SystemActors.Retention, ct);
            db.KycSessionEvents.Add(new KycSessionEvent
            {
                KycSessionId = g.Key,
                EventType = KycEventType.EVIDENCE_DELETED,
                Message = $"{g.Count()} image(s) purged by the retention policy",
                DataJson = JsonSerializer.Serialize(new { count = g.Count(), by = SystemActors.Retention.UserName }),
                OccurredAt = now,
            });
        }
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Retention purge deleted {Count} evidence file(s)", due.Count);
        return due.Count + expired;
    }

    /// <summary>Only when a masked-text period has been configured; there is deliberately no default.</summary>
    private async Task PurgeMaskedTextAsync(RetentionOptions o, DateTimeOffset now, CancellationToken ct)
    {
        if (o.MaskedTextRetentionDays is not { } days || days < 0) return;
        var cutoff = now.AddDays(-days);
        var finished = EvidenceRetentionPolicy.Finished;
        var due = await db.DocumentOcrTexts
            .Where(t => db.KycSessions.Any(s => s.Id == t.KycSessionId && finished.Contains(s.Status)
                && s.ReviewStatus != ReviewStatus.PENDING && s.ReviewStatus != ReviewStatus.INFO_REQUESTED
                && s.CompletedAt != null && s.CompletedAt < cutoff))
            .Take(200).ToListAsync(ct);
        if (due.Count == 0) return;
        db.DocumentOcrTexts.RemoveRange(due);
        foreach (var t in due)
            audit.Record(SystemActors.Retention, "OCR_MASKED_TEXT_PURGED", nameof(DocumentOcrResult), t.DocumentOcrResultId.ToString(), null,
                new { sessionId = t.KycSessionId, resultId = t.DocumentOcrResultId, retentionDays = days });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Retention purge deleted the masked text of {Count} document reading(s)", due.Count);
    }
}

/// <summary>Expires sessions that were abandoned (no state change within the idle timeout).</summary>
public sealed class SessionExpiryJob(
    IServiceScopeFactory scopes,
    IOptions<SessionExpiryOptions> options,
    TimeProvider clock,
    ILogger<SessionExpiryJob> logger)
{
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        var idleCutoff = now.AddMinutes(-o.IdleTimeoutMinutes);
        var infoCutoff = now.AddHours(-o.InfoRequestIdleTimeoutHours);
        var lifetimeCutoff = now.AddHours(-o.MaxLifetimeHours);

        List<(Guid Id, string Reason)> candidates;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var rows = await db.KycSessions.AsNoTracking()
                .Where(s => (s.Status == SessionStatus.CREATED || s.Status == SessionStatus.IN_PROGRESS)
                    && (s.ReviewStatus == ReviewStatus.INFO_REQUESTED
                        ? s.UpdatedAt < infoCutoff
                        : s.UpdatedAt < idleCutoff || s.CreatedAt < lifetimeCutoff))
                .OrderBy(s => s.UpdatedAt)
                .Select(s => new { s.Id, s.ReviewStatus, s.UpdatedAt, s.CreatedAt })
                .Take(200)
                .ToListAsync(ct);
            candidates = rows.Select(r => (r.Id,
                r.ReviewStatus == ReviewStatus.INFO_REQUESTED
                    ? $"No response to the reviewer's information request within {o.InfoRequestIdleTimeoutHours} h"
                    : r.UpdatedAt < idleCutoff
                        ? $"No activity for {o.IdleTimeoutMinutes} minutes"
                        : $"Maximum session lifetime of {o.MaxLifetimeHours} h reached")).ToList();
        }

        var expired = 0;
        foreach (var (id, reason) in candidates)
        {
            // One scope per session: a fresh DbContext and session service, so one failure cannot affect the rest.
            using var scope = scopes.CreateScope();
            try
            {
                if (await scope.ServiceProvider.GetRequiredService<IKycSessionService>().ExpireAsync(id, reason, ct)) expired++;
            }
            catch (DbUpdateConcurrencyException)
            {
                // The applicant acted at the same moment; their change wins and the next sweep re-evaluates.
                logger.LogInformation("Session {Id} changed during expiry; skipped", id);
            }
        }
        if (expired > 0) logger.LogInformation("Expired {Count} abandoned session(s)", expired);
        return expired;
    }
}

/// <summary>Encrypts evidence files written by Phase 1 (plaintext) in place. Idempotent; runs at startup.</summary>
public sealed class EvidenceEncryptionMigrator(KycDbContext db, IEvidenceStorage storage, ILogger<EvidenceEncryptionMigrator> logger)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var keys = await db.CapturedEvidence.AsNoTracking().Where(e => e.DeletedAt == null).Select(e => e.StorageKey).ToListAsync(ct);
        var converted = 0;
        foreach (var key in keys)
        {
            try
            {
                if (await storage.EnsureEncryptedAsync(key, ct)) converted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not encrypt legacy evidence file: {Error}", ex.Message);
            }
        }
        if (converted > 0) logger.LogWarning("Encrypted {Count} legacy plaintext evidence file(s) at rest", converted);
        return converted;
    }
}

/// <summary>
/// Runs session expiry and evidence retention on their own intervals. Failures are logged and retried on
/// the next tick; the API keeps serving. State is persisted, so a restart loses nothing.
/// </summary>
public sealed class MaintenanceService(
    IServiceScopeFactory scopes,
    IOptions<SessionExpiryOptions> expiry,
    IOptions<RetentionOptions> retention,
    EvidencePreservation preservation,
    ILogger<MaintenanceService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var loops = new List<Task>();
        if (preservation.Active)
            logger.LogWarning("EVIDENCE PRESERVATION IS ACTIVE ({Reason}): no stored image, text or identifier is deleted", preservation.Reason);
        else if (!retention.Value.Enabled)
            logger.LogWarning("Retention is DISABLED: nothing is deleted automatically, including after a final decision");
        if (expiry.Value.Enabled)
            loops.Add(LoopAsync("session expiry", TimeSpan.FromSeconds(Math.Max(5, expiry.Value.SweepIntervalSeconds)),
                sp => sp.GetRequiredService<SessionExpiryJob>().RunOnceAsync(stoppingToken), stoppingToken));
        if (retention.Value.Enabled)
            loops.Add(LoopAsync("evidence retention", TimeSpan.FromMinutes(Math.Max(1, retention.Value.SweepIntervalMinutes)),
                sp => sp.GetRequiredService<EvidenceRetentionJob>().RunOnceAsync(stoppingToken), stoppingToken));
        if (retention.Value.Enabled)
            loops.Add(LoopAsync("pending originals retention", TimeSpan.FromMinutes(Math.Max(1, retention.Value.SweepIntervalMinutes)),
                sp => sp.GetRequiredService<PendingOriginalsService>().RunDueAsync(stoppingToken), stoppingToken));
        if (retention.Value.PurgeWorkerEnabled)
            loops.Add(LoopAsync("final-decision purge", TimeSpan.FromSeconds(Math.Max(5, retention.Value.PurgeSweepSeconds)),
                sp => sp.GetRequiredService<CasePurgeService>().RunDueAsync(stoppingToken), stoppingToken));
        if (retention.Value.MaskedTextRetentionDays is null)
            logger.LogWarning("Retention:MaskedTextRetentionDays is not set: masked OCR text is kept indefinitely. " +
                              "This awaits an owner decision before real applicant data is used.");
        return Task.WhenAll(loops);
    }

    private async Task LoopAsync(string name, TimeSpan interval, Func<IServiceProvider, Task<int>> run, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                await run(scope.ServiceProvider);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Maintenance job '{Job}' failed; it will run again in {Interval}", name, interval);
            }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }
}
