using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

/// <summary>
/// Destroys the raw images, unmasked OCR text and stored full identifiers of a finally decided case (see
/// <see cref="FinalDecision"/>), then every other copy of personal data it holds (decision D1, <see cref="CaseMinimisation"/>).
/// The structured decision, statuses, reason codes and the audit trail stay.
/// <para>
/// The requirement is durable: a <see cref="CasePurge"/> row is written with the decision. Each attempt deletes what it can,
/// carries on past failures, and reports COMPLETED only after checking that no file, unmasked text or identifier is left;
/// otherwise the row stays INCOMPLETE and is retried with backoff, for as long as it takes, across restarts. A completed case is
/// checked once more later, to remove anything a request that was in flight during the decision may have left behind.
/// </para>
/// Each attempt runs in its own scopes so it can never disturb the caller's unit of work.
/// </summary>
public sealed class CasePurgeService(
    IServiceScopeFactory scopes,
    IOptions<RetentionOptions> options,
    EvidencePreservation preservation,
    TimeProvider clock,
    ILogger<CasePurgeService> logger)
{
    public const string Reason = "Final decision";
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan VerifyAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromHours(1);

    public static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromTicks(Math.Min(MaxRetry.Ticks, FirstRetry.Ticks * (1L << Math.Clamp(attempts - 1, 0, 16))));

    /// <summary>Immediate attempt after a decision. Never fails the request that made the decision: the worker retries.</summary>
    public async Task TryExecuteAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        try
        {
            await ExecuteAsync(sessionId, actor, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Purge of session {SessionId} failed ({Error}); it will be retried", sessionId, ex.GetType().Name);
        }
    }

    /// <summary>Works every record that is due. Called at startup and then periodically.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        if (preservation.Active || !options.Value.PurgeRawOnFinalDecision) return 0;
        await AdoptReviewedCasesAsync(ct);
        List<Guid> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var now = clock.GetUtcNow();
            due = await db.CasePurges.AsNoTracking().Where(p => p.NextAttemptAt != null && p.NextAttemptAt <= now)
                .OrderBy(p => p.NextAttemptAt).Select(p => p.KycSessionId).Take(50).ToListAsync(ct);
        }
        foreach (var id in due) await TryExecuteAsync(id, SystemActors.Retention, ct);
        return due.Count;
    }

    /// <summary>
    /// Cases a reviewer decided before purge records existed, whose images are still there. Only the rule that already applied to
    /// them (approval or rejection by a reviewer) is honoured; automated outcomes from before this change are not touched.
    /// </summary>
    private async Task AdoptReviewedCasesAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var missed = await db.KycSessions.AsNoTracking()
            .Where(s => s.RawPurgeOnDecision
                && (s.Outcome == VerificationOutcome.REVIEW_APPROVED || s.Outcome == VerificationOutcome.REVIEW_REJECTED)
                && !db.CasePurges.Any(p => p.KycSessionId == s.Id)
                && db.CapturedEvidence.Any(e => e.KycSessionId == s.Id && e.DeletedAt == null))
            .Select(s => new { s.Id, s.Outcome }).Take(50).ToListAsync(ct);
        if (missed.Count == 0) return;
        var now = clock.GetUtcNow();
        db.CasePurges.AddRange(missed.Select(s => new CasePurge
        {
            Id = Guid.NewGuid(), KycSessionId = s.Id, Trigger = s.Outcome, Status = CasePurgeStatus.PENDING, RequiredAt = now, NextAttemptAt = now,
        }));
        await db.SaveChangesAsync(ct);
    }

    public async Task ExecuteAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        if (preservation.Active || !options.Value.PurgeRawOnFinalDecision || !await ClaimAsync(sessionId, ct)) return;
        if (!await MayPurgeAsync(sessionId, ct)) return;


        var failures = new List<string>();
        var images = 0;
        var values = 0;
        try { images = await DeleteFilesAsync(sessionId, actor, failures, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Failed("IMAGE_PURGE_FAILED", ex); }
        try { values = await DeleteValuesAsync(sessionId, actor, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Failed("TEXT_PURGE_FAILED", ex); }
        try { values += await MinimiseAsync(sessionId, actor, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Failed("MINIMISATION_FAILED", ex); }
        try { await VerifyAsync(sessionId, failures, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Failed("VERIFICATION_FAILED", ex); }
        await RecordAsync(sessionId, actor, images, values, failures, ct);

        void Failed(string code, Exception ex)
        {
            failures.Add(code);
            logger.LogError("Purge step {Code} of session {SessionId} failed ({Error})", code, sessionId, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Nothing is destroyed for a case whose outcome, as it stands now, is not a final decision, whatever its record says.
    /// Such a record is withdrawn (it would otherwise bar recapture and keep a later decision from getting its own); one
    /// that already completed is kept as history and is not swept again.
    /// A purge that rests on an automated approval is carried out only if that approval still stands up: a simulated or
    /// unapproved pass destroys nothing. The record stays visible as incomplete.
    /// </summary>
    private async Task<bool> MayPurgeAsync(Guid sessionId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var row = await db.CasePurges.SingleAsync(p => p.KycSessionId == sessionId, ct);
        var outcome = await db.KycSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.Outcome).SingleAsync(ct);
        if (!FinalDecision.IsFinal(outcome))
        {
            if (row.Status == CasePurgeStatus.COMPLETED) row.NextAttemptAt = null;
            else
            {
                db.CasePurges.Remove(row);
                scope.ServiceProvider.GetRequiredService<IAuditService>().Record(SystemActors.Retention, "PURGE_WITHDRAWN", "KycSession",
                    sessionId.ToString(), null, new { trigger = row.Trigger.ToString(), outcome = outcome.ToString() });
            }
            await db.SaveChangesAsync(ct);
            logger.LogWarning("Session {SessionId} was not purged: its outcome {Outcome} is not a final decision", sessionId, outcome);
            return false;
        }
        if (row.Trigger != VerificationOutcome.DEMO_PASSED) return true;
        var blockers = await scope.ServiceProvider.GetRequiredService<IAutomatedApprovalGate>().BlockersAsync(sessionId, ct);
        if (blockers.Count == 0) return true;
        row.Status = CasePurgeStatus.INCOMPLETE;
        row.LastFailure = "APPROVAL_NOT_VALID";
        row.NextAttemptAt = null;
        await db.SaveChangesAsync(ct);
        logger.LogError("Session {SessionId} was not purged: its automated approval is not valid ({Blockers})", sessionId, string.Join(',', blockers));
        return false;
    }

    /// <summary>Takes the record for one attempt. A concurrent attempt loses on the row version or sees the lease.</summary>
    private async Task<bool> ClaimAsync(Guid sessionId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var row = await db.CasePurges.SingleOrDefaultAsync(p => p.KycSessionId == sessionId, ct);
        var now = clock.GetUtcNow();
        if (row?.NextAttemptAt is not { } due || due > now) return false;
        row.Attempts++;
        row.LastAttemptAt = now;
        row.NextAttemptAt = now + Lease;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return false; }
        return true;
    }

    /// <summary>Returns the number of files destroyed.</summary>
    private async Task<int> DeleteFilesAsync(Guid sessionId, AdminActor actor, List<string> failures, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IEvidenceStorage>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();

        var evidence = await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var deleted = 0;
        var stillThere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in evidence.Where(e => e.DeletedAt == null))
        {
            try { await storage.DeleteAsync(e.StorageKey, ct); }   // already missing counts as deleted
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stillThere.Add(e.StorageKey);
                logger.LogError("Purge of evidence {EvidenceId} failed ({Error})", e.Id, ex.GetType().Name);
                continue;
            }
            e.DeletedAt = now;
            e.DeletedBy = actor.UserName;
            e.DeletionReason = Reason;
            deleted++;
            audit.Record(actor, "EVIDENCE_PURGED", "CapturedEvidence", e.Id.ToString(), null,
                new { sessionId, e.EvidenceType, reason = Reason });
        }
        if (stillThere.Count > 0) failures.Add("IMAGE_DELETE_FAILED");

        // Files no record points at (an interrupted upload, a temporary copy) go too.
        var orphans = 0;
        foreach (var key in await storage.ListSessionKeysAsync(sessionId, ct))
        {
            if (stillThere.Contains(key)) continue;
            try { if (await storage.DeleteAsync(key, ct)) orphans++; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add("FILE_DELETE_FAILED");
                logger.LogError("Purge of an unreferenced file of session {SessionId} failed ({Error})", sessionId, ex.GetType().Name);
            }
        }

        if (deleted > 0)
            db.KycSessionEvents.Add(new KycSessionEvent
            {
                KycSessionId = sessionId,
                EventType = KycEventType.EVIDENCE_DELETED,
                Message = $"{deleted} image(s) deleted after the final decision",
                DataJson = JsonSerializer.Serialize(new { count = deleted, by = actor.UserName }),
                OccurredAt = now,
            });
        await db.SaveChangesAsync(ct);
        return deleted + orphans;
    }

    private async Task<int> DeleteValuesAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var removed = await scope.ServiceProvider.GetRequiredService<IDocumentOcrService>().PurgeSessionAsync(sessionId, actor, ct);
        if (removed > 0) await scope.ServiceProvider.GetRequiredService<KycDbContext>().SaveChangesAsync(ct);
        return removed;
    }

    /// <summary>Decision D1. Saved on its own, so that it neither depends on nor undoes the steps before it.</summary>
    private async Task<int> MinimiseAsync(Guid sessionId, AdminActor actor, CancellationToken ct)
    {
        preservation.ThrowIfActive();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var removed = await CaseMinimisation.ApplyAsync(db, sessionId, clock.GetUtcNow(), ct);
        if (removed.Total == 0) return 0;
        scope.ServiceProvider.GetRequiredService<IAuditService>().Record(actor, "PERSONAL_DATA_MINIMISED", "KycSession",
            sessionId.ToString(), null, removed);
        await db.SaveChangesAsync(ct);
        return removed.Total;
    }

    /// <summary>Success is only reported after looking: no stored file, no live image record, no unmasked or personal value.</summary>
    private async Task VerifyAsync(Guid sessionId, List<string> failures, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IEvidenceStorage>();
        if ((await storage.ListSessionKeysAsync(sessionId, ct)).Count > 0) failures.Add("FILES_REMAIN");
        if (await db.CapturedEvidence.AnyAsync(e => e.KycSessionId == sessionId && e.DeletedAt == null, ct)) failures.Add("IMAGE_RECORDS_REMAIN");
        if (await db.DocumentOcrTexts.AnyAsync(t => t.KycSessionId == sessionId && t.UnmaskedCiphertext != null, ct)
            || await db.RestrictedIdentifiers.AnyAsync(x => x.KycSessionId == sessionId, ct))
            failures.Add("PROTECTED_VALUES_REMAIN");
        // A dry run of the minimisation in a scope that is thrown away: anything it would still remove is still there.
        var left = await CaseMinimisation.ApplyAsync(db, sessionId, clock.GetUtcNow(), ct);
        if (left.Total > 0 || left.Deferred) failures.Add("PERSONAL_DATA_REMAINS");
    }

    private async Task RecordAsync(Guid sessionId, AdminActor actor, int images, int values, List<string> failures, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var row = await db.CasePurges.SingleAsync(p => p.KycSessionId == sessionId, ct);
        var now = clock.GetUtcNow();
        var wasCompleted = row.Status == CasePurgeStatus.COMPLETED;
        var previousFailure = row.LastFailure;
        row.ImagesDeleted += images;
        row.ValuesDeleted += values;

        if (failures.Count == 0)
        {
            row.Status = CasePurgeStatus.COMPLETED;
            row.LastFailure = null;
            if (!wasCompleted)
            {
                row.CompletedAt = now;
                row.NextAttemptAt = now + VerifyAfter;
                audit.Record(actor, "PURGE_COMPLETED", "KycSession", sessionId.ToString(), null,
                    new { trigger = row.Trigger.ToString(), attempt = row.Attempts, images = row.ImagesDeleted, values = row.ValuesDeleted });
            }
            else
            {
                row.VerifiedAt = now;
                row.NextAttemptAt = null;
                if (images + values > 0)
                    audit.Record(actor, "PURGE_LATE_MATERIAL_REMOVED", "KycSession", sessionId.ToString(), null, new { files = images, values });
            }
            logger.LogInformation("Final-decision purge of session {SessionId} completed ({Images} file(s), {Values} protected value(s))",
                sessionId, row.ImagesDeleted, row.ValuesDeleted);
        }
        else
        {
            row.Status = CasePurgeStatus.INCOMPLETE;
            row.LastFailure = string.Join(',', failures.Distinct());
            row.NextAttemptAt = now + RetryDelay(row.Attempts);
            // Audit the first failure and every change, not every identical retry.
            if (row.LastFailure != previousFailure)
                audit.Record(actor, "PURGE_INCOMPLETE", "KycSession", sessionId.ToString(), null,
                    new { attempt = row.Attempts, failures = row.LastFailure });
            logger.LogWarning("Final-decision purge of session {SessionId} is incomplete ({Failures}); next attempt {Next:u}",
                sessionId, row.LastFailure, row.NextAttemptAt);
        }
        await db.SaveChangesAsync(ct);
    }
}
