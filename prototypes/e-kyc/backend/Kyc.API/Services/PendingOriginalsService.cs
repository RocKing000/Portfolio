using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Workflow;
using Kyc.API.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kyc.API.Services;

/// <summary>A pending case whose original images are still held, and when they fall due for deletion.</summary>
public sealed record PendingOriginalsDto(
    Guid SessionId, string Reference, string Status, string ReviewStatus, int LiveImages, DateTimeOffset LastActivityAt,
    DateTimeOffset DeleteAfter, DateTimeOffset? ExtendedUntil, bool ApproachingExpiry, bool Overdue);

/// <summary><see cref="DeletionActive"/> is false while preservation applies or retention is off: nothing is then deleted.</summary>
public sealed record PendingOriginalsListDto(int RetentionDays, int WarningDays, bool DeletionActive, IReadOnlyList<PendingOriginalsDto> Cases);

public sealed record ExtendOriginalsRequest(string Justification, int Days);

/// <summary>
/// Owner decision D2: the originals of a case that is still pending are kept at most 30 days after the last thing the applicant
/// or a reviewer did with it. Deletion is neither approval nor rejection: the case keeps its status.
/// <list type="bullet">
/// <item>Activity is a capture, a session or liveness step by the applicant, or a reviewer's recorded action. Looking at a case
/// is not activity, and nothing the system does on its own is.</item>
/// <item>An extension is an append-only audit record with its justification, and is what the due date is read from.</item>
/// <item>The record of a deletion is the image rows (kept, marked deleted), a session event and an audit record.</item>
/// <item>Cancelled, expired and finally decided cases have their own rules and are not touched here.</item>
/// <item>Cases created before <see cref="EvidencePreservation.HistoricalCutoff"/> are never touched (decision D13).</item>
/// </list>
/// </summary>
public sealed class PendingOriginalsService(
    IServiceScopeFactory scopes,
    IOptions<RetentionOptions> options,
    EvidencePreservation preservation,
    TimeProvider clock,
    ILogger<PendingOriginalsService> logger)
{
    public const int MaxDays = ContractInfo.MaxPendingRetentionDays;
    public const string ExtensionAction = "RETENTION_EXTENDED";
    public const string DeletionAction = "PENDING_ORIGINALS_DELETED";

    private static readonly KycEventType[] ApplicantActivity =
    [
        KycEventType.SESSION_CREATED, KycEventType.SESSION_STARTED, KycEventType.DOCUMENT_CAPTURED, KycEventType.SELFIE_CAPTURED,
        KycEventType.REQUIREMENT_SIDE_CAPTURED, KycEventType.REQUIREMENT_CAPTURE_REJECTED, KycEventType.REQUIREMENT_SKIPPED,
        KycEventType.LIVENESS_CHALLENGE_ISSUED, KycEventType.LIVENESS_OUTCOME, KycEventType.CAPTURE_MANUAL_FALLBACK,
        KycEventType.ASSISTED_REVIEW_REQUESTED,
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Due(Guid SessionId, DateTimeOffset LastActivityAt, DateTimeOffset DeleteAfter, DateTimeOffset? ExtendedUntil);

    /// <summary>Never more than 30 days, whatever is configured.</summary>
    private int Days => Math.Clamp(options.Value.PendingOriginalRetentionDays, 1, MaxDays);
    private int WarningDays => Math.Clamp(options.Value.PendingOriginalWarningDays, 0, MaxDays);
    private bool DeletionActive => !preservation.Active && options.Value.Enabled;

    private static IQueryable<KycSession> Pending(KycDbContext db)
    {
        var final = Enum.GetValues<VerificationOutcome>().Where(FinalDecision.IsFinal).ToArray();
        var cutoff = EvidencePreservation.HistoricalCutoff;
        return db.KycSessions.AsNoTracking().Where(s => s.CreatedAt >= cutoff
            && s.Status != SessionStatus.CANCELLED && s.Status != SessionStatus.EXPIRED
            && !final.Contains(s.Outcome)
            && !db.CasePurges.Any(p => p.KycSessionId == s.Id)
            && db.CapturedEvidence.Any(e => e.KycSessionId == s.Id && e.DeletedAt == null));
    }

    private async Task<List<Due>> DueDatesAsync(KycDbContext db, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var result = new List<Due>(ids.Count);
        foreach (var batch in ids.Chunk(500))
        {
            var captured = await db.CapturedEvidence.AsNoTracking().Where(e => batch.Contains(e.KycSessionId))
                .GroupBy(e => e.KycSessionId).Select(g => new { g.Key, At = g.Max(e => e.CapturedAt) }).ToDictionaryAsync(x => x.Key, x => x.At, ct);
            var events = await db.KycSessionEvents.AsNoTracking()
                .Where(e => batch.Contains(e.KycSessionId) && ApplicantActivity.Contains(e.EventType))
                .GroupBy(e => e.KycSessionId).Select(g => new { g.Key, At = g.Max(e => e.OccurredAt) }).ToDictionaryAsync(x => x.Key, x => x.At, ct);
            var reviews = await db.ReviewRecords.AsNoTracking().Where(r => batch.Contains(r.KycSessionId))
                .GroupBy(r => r.KycSessionId).Select(g => new { g.Key, At = g.Max(r => r.CreatedAt) }).ToDictionaryAsync(x => x.Key, x => x.At, ct);
            var names = batch.Select(i => i.ToString()).ToList();
            var extensions = await db.AdminAuditLogs.AsNoTracking()
                .Where(a => a.Action == ExtensionAction && a.EntityType == "KycSession" && names.Contains(a.EntityId!))
                .Select(a => new { a.EntityId, a.NewValue }).ToListAsync(ct);
            var until = extensions.GroupBy(a => Guid.Parse(a.EntityId!)).ToDictionary(g => g.Key,
                g => g.Max(a => JsonSerializer.Deserialize<ExtensionRecord>(a.NewValue!, Json)!.Until));

            foreach (var id in batch)
            {
                var last = new[] { captured.GetValueOrDefault(id), events.GetValueOrDefault(id), reviews.GetValueOrDefault(id) }.Max();
                DateTimeOffset? extended = until.TryGetValue(id, out var u) ? u : null;
                var due = last.AddDays(Days);
                result.Add(new(id, last, extended > due ? extended.Value : due, extended));
            }
        }
        return result;
    }

    private sealed record ExtensionRecord(DateTimeOffset Until, int Days, string Justification);

    /// <summary>Deletes what has fallen due. Returns the number of images deleted. Safe to repeat: what failed is found again.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        if (!DeletionActive) return 0;
        var now = clock.GetUtcNow();
        List<Guid> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            // Activity is never earlier than creation, so a case created within the period cannot be due.
            var oldEnough = now.AddDays(-Days);
            var ids = await Pending(db).Where(s => s.CreatedAt <= oldEnough).OrderBy(s => s.CreatedAt).Select(s => s.Id).ToListAsync(ct);
            due = (await DueDatesAsync(db, ids, ct)).Where(d => d.DeleteAfter <= now).OrderBy(d => d.DeleteAfter)
                .Take(100).Select(d => d.SessionId).ToList();
        }

        var deleted = 0;
        foreach (var id in due)
        {
            try { deleted += await ExecuteAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("Retention of pending session {SessionId} failed ({Error}); it will be retried", id, ex.GetType().Name);
            }
        }
        return deleted;
    }

    private async Task<int> ExecuteAsync(Guid sessionId, CancellationToken ct)
    {
        preservation.ThrowIfActive();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IEvidenceStorage>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        var ocr = scope.ServiceProvider.GetRequiredService<IDocumentOcrService>();
        var actor = SystemActors.Retention;
        var now = clock.GetUtcNow();

        // Looked at again just before deleting: the case may have been decided, extended or worked on since it was listed.
        if (!await Pending(db).AnyAsync(s => s.Id == sessionId, ct)) return 0;
        var due = (await DueDatesAsync(db, [sessionId], ct))[0];
        if (due.DeleteAfter > now) return 0;

        var live = await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId && e.DeletedAt == null).ToListAsync(ct);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var deletedIds = new List<Guid>();
        int missing = 0, failed = 0;
        foreach (var e in live)
        {
            var there = true;
            try { there = await storage.DeleteAsync(e.StorageKey, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                kept.Add(e.StorageKey);
                logger.LogError("Retention delete of evidence {EvidenceId} failed ({Error})", e.Id, ex.GetType().Name);
                continue;
            }
            if (!there) missing++;
            e.DeletedAt = now;
            e.DeletedBy = actor.UserName;
            e.DeletionReason = there
                ? $"Pending case: no applicant or reviewer activity within the retention period ({Days} days)"
                : "Pending case past its retention period: the file was already missing";
            deletedIds.Add(e.Id);
            audit.Record(actor, "EVIDENCE_PURGED", "CapturedEvidence", e.Id.ToString(), null,
                new { sessionId, e.EvidenceType, reason = "PENDING_RETENTION", fileMissing = !there });
        }

        // Files no record points at (an interrupted upload) are originals too.
        try
        {
            foreach (var key in await storage.ListSessionKeysAsync(sessionId, ct))
                if (!kept.Contains(key)) await storage.DeleteAsync(key, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Retention of unreferenced files of session {SessionId} failed ({Error})", sessionId, ex.GetType().Name);
        }

        if (deletedIds.Count > 0)
        {
            await ocr.PurgeForEvidenceAsync(sessionId, deletedIds, actor, ct);
            db.KycSessionEvents.Add(new KycSessionEvent
            {
                KycSessionId = sessionId,
                EventType = KycEventType.EVIDENCE_DELETED,
                Message = $"{deletedIds.Count} image(s) of the pending case deleted by the retention policy",
                DataJson = JsonSerializer.Serialize(new { count = deletedIds.Count, by = actor.UserName }, Json),
                OccurredAt = now,
            });
            audit.Record(actor, DeletionAction, "KycSession", sessionId.ToString(), null, new
            {
                images = deletedIds.Count, filesMissing = missing, failed, lastActivityAt = due.LastActivityAt,
                deleteAfter = due.DeleteAfter, retentionDays = Days,
            });
        }
        await db.SaveChangesAsync(ct);
        return deletedIds.Count;
    }

    /// <summary>Pending cases that still hold originals, soonest due first.</summary>
    public async Task<PendingOriginalsListDto> ListAsync(bool approachingOnly, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var now = clock.GetUtcNow();
        var sessions = await Pending(db)
            .Select(s => new { s.Id, s.Reference, s.Status, s.ReviewStatus, Images = db.CapturedEvidence.Count(e => e.KycSessionId == s.Id && e.DeletedAt == null) })
            .ToDictionaryAsync(s => s.Id, ct);
        var cases = (await DueDatesAsync(db, sessions.Keys.ToList(), ct))
            .Select(d => (d, s: sessions[d.SessionId], approaching: d.DeleteAfter <= now.AddDays(WarningDays)))
            .Where(x => !approachingOnly || x.approaching)
            .OrderBy(x => x.d.DeleteAfter).Take(200)
            .Select(x => new PendingOriginalsDto(x.s.Id, x.s.Reference, x.s.Status.ToString(), x.s.ReviewStatus.ToString(), x.s.Images,
                x.d.LastActivityAt, x.d.DeleteAfter, x.d.ExtendedUntil, x.approaching, x.d.DeleteAfter <= now))
            .ToList();
        return new(Days, WarningDays, DeletionActive, cases);
    }

    /// <summary>Keeps a pending case's originals until <paramref name="days"/> from now. Justification required, audited.</summary>
    public async Task<PendingOriginalsDto> ExtendAsync(Guid sessionId, string justification, int days, AdminActor actor, CancellationToken ct)
    {
        justification = justification?.Trim() ?? "";
        if (justification.Length is < 10 or > 500)
            throw new RequestValidationException("justification", "A justification of 10 to 500 characters is required.");
        if (days is < 1 or > MaxDays) throw new RequestValidationException("days", $"An extension is 1 to {MaxDays} days.");

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        if (!await db.KycSessions.AnyAsync(s => s.Id == sessionId, ct)) throw new KeyNotFoundException("Session not found.");
        var session = await Pending(db).SingleOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new WorkflowViolationException("EXTENSION_NOT_APPLICABLE",
                "Only a pending case that still holds its original images can be extended.");
        if (Decisions.ReviewPolicy.ContainsIdentifier(justification)
            || Decisions.ReviewPolicy.RepeatsCaseValue(justification, await CaseMinimisation.ReadValuesAsync(db, sessionId, ct)))
            throw new RequestValidationException("justification", Decisions.ReviewPolicy.CaseValueError);

        var until = clock.GetUtcNow().AddDays(days);
        audit.Record(actor, ExtensionAction, "KycSession", sessionId.ToString(), null, new ExtensionRecord(until, days, justification));
        await db.SaveChangesAsync(ct);
        var due = (await DueDatesAsync(db, [sessionId], ct))[0];
        var now = clock.GetUtcNow();
        return new(session.Id, session.Reference, session.Status.ToString(), session.ReviewStatus.ToString(),
            await db.CapturedEvidence.CountAsync(e => e.KycSessionId == sessionId && e.DeletedAt == null, ct),
            due.LastActivityAt, due.DeleteAfter, due.ExtendedUntil, due.DeleteAfter <= now.AddDays(WarningDays), due.DeleteAfter <= now);
    }
}
