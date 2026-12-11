using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Microsoft.EntityFrameworkCore;

namespace Kyc.API.Repositories;

public sealed class KycSessionRepository(KycDbContext db) : IKycSessionRepository
{
    public Task<KycSession?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.KycSessions.FirstOrDefaultAsync(s => s.Id == id, ct);

    public void Add(KycSession session) => db.KycSessions.Add(session);
    public void AddEvents(IEnumerable<KycSessionEvent> events) => db.KycSessionEvents.AddRange(events);
    public void AddEvidence(CapturedEvidence evidence) => db.CapturedEvidence.Add(evidence);
    public void AddResults(IEnumerable<VerificationResult> results) => db.VerificationResults.AddRange(results);

    public async Task<CapturedEvidence?> GetCurrentEvidenceAsync(Guid sessionId, EvidenceType type, CancellationToken ct = default)
    {
        // Include not-yet-saved evidence added during this unit of work.
        var local = db.CapturedEvidence.Local.Where(e => e.KycSessionId == sessionId && e.EvidenceType == type && e.IsCurrent)
            .OrderByDescending(e => e.CapturedAt).FirstOrDefault();
        return local ?? await db.CapturedEvidence
            .Where(e => e.KycSessionId == sessionId && e.EvidenceType == type && e.IsCurrent)
            .OrderByDescending(e => e.CapturedAt).FirstOrDefaultAsync(ct);
    }

    public Task<List<CapturedEvidence>> GetEvidenceAsync(Guid sessionId, CancellationToken ct = default) =>
        db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == sessionId).OrderBy(e => e.CapturedAt).ToListAsync(ct);

    public Task<List<CapturedEvidence>> GetEvidenceForUpdateAsync(Guid sessionId, CancellationToken ct = default) =>
        db.CapturedEvidence.Where(e => e.KycSessionId == sessionId).OrderBy(e => e.CapturedAt).ToListAsync(ct);

    public async Task SupersedeEvidenceAsync(Guid sessionId, EvidenceType type, CancellationToken ct = default)
    {
        var items = await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId && e.EvidenceType == type && e.IsCurrent).ToListAsync(ct);
        items.ForEach(e => e.IsCurrent = false);
    }

    public async Task SupersedeEvidenceAsync(Guid sessionId, string requirementKey, string sideKey, CancellationToken ct = default)
    {
        var items = await db.CapturedEvidence.Where(e => e.KycSessionId == sessionId && e.RequirementKey == requirementKey && e.SideKey == sideKey && e.IsCurrent).ToListAsync(ct);
        items.ForEach(e => e.IsCurrent = false);
    }

    public async Task<CapturedEvidence?> GetEvidenceAsync(Guid sessionId, Guid evidenceId, CancellationToken ct = default) =>
        await db.CapturedEvidence.FirstOrDefaultAsync(e => e.KycSessionId == sessionId && e.Id == evidenceId, ct) ?? db.CapturedEvidence.Local.FirstOrDefault(e => e.KycSessionId == sessionId && e.Id == evidenceId);

    public async Task<CapturedEvidence?> GetCurrentRequirementEvidenceAsync(Guid sessionId, string requirementKey, string sideKey, CancellationToken ct = default)
    {
        var local = db.CapturedEvidence.Local.Where(e => e.KycSessionId == sessionId && e.RequirementKey == requirementKey && e.SideKey == sideKey && e.IsCurrent)
            .OrderByDescending(e => e.CapturedAt).FirstOrDefault();
        return local ?? await db.CapturedEvidence
            .Where(e => e.KycSessionId == sessionId && e.RequirementKey == requirementKey && e.SideKey == sideKey && e.IsCurrent)
            .OrderByDescending(e => e.CapturedAt).FirstOrDefaultAsync(ct);
    }

    public async Task<List<SessionRequirementProgress>> GetProgressAsync(Guid sessionId, CancellationToken ct = default)
    {
        await db.SessionRequirementProgress.Where(p => p.KycSessionId == sessionId).LoadAsync(ct);
        return db.SessionRequirementProgress.Local.Where(p => p.KycSessionId == sessionId).ToList();
    }

    public void AddProgress(IEnumerable<SessionRequirementProgress> rows) => db.SessionRequirementProgress.AddRange(rows);

    public void AddExpiredPurge(ExpiredEvidencePurge purge) => db.ExpiredEvidencePurges.Add(purge);

    public void DiscardProgress(IEnumerable<SessionRequirementProgress> rows)
    {
        foreach (var r in rows) db.Entry(r).State = EntityState.Detached;
    }

    public void TouchSession(KycSession session) => db.Entry(session).Property(s => s.ProgressPercent).IsModified = true;

    public async Task SupersedeResultsAsync(Guid sessionId, StationKey station, CancellationToken ct = default)
    {
        var items = await db.VerificationResults.Where(r => r.KycSessionId == sessionId && r.Station == station && r.IsCurrent).ToListAsync(ct);
        items.ForEach(r => r.IsCurrent = false);
    }

    public Task<List<KycSessionEvent>> GetEventsAsync(Guid sessionId, CancellationToken ct = default) =>
        db.KycSessionEvents.AsNoTracking().Where(e => e.KycSessionId == sessionId).OrderBy(e => e.Id).ToListAsync(ct);

    public Task<List<VerificationResult>> GetResultsAsync(Guid sessionId, bool currentOnly, CancellationToken ct = default) =>
        db.VerificationResults.AsNoTracking()
            .Where(r => r.KycSessionId == sessionId && (!currentOnly || r.IsCurrent))
            .OrderBy(r => r.CreatedAt).ToListAsync(ct);

    public async Task<(List<KycSession> Items, int Total)> SearchAsync(SessionStatus? status, string? search, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.KycSessions.AsNoTracking();
        if (status is not null) q = q.Where(s => s.Status == status);
        if (!string.IsNullOrWhiteSpace(search)) q = q.Where(s => s.Reference.Contains(search));
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(s => s.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }

    public IQueryable<KycSession> Query() => db.KycSessions.AsNoTracking();
    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}

public sealed class WorkflowRepository(KycDbContext db) : IWorkflowRepository
{
    private IQueryable<WorkflowVersion> Versions => db.WorkflowVersions
        .Include(v => v.WorkflowDefinition)
        .Include(v => v.Stations).ThenInclude(s => s.Configuration)
        .Include(v => v.Requirements).ThenInclude(r => r.Sides);

    public Task<WorkflowVersion?> GetActivePublishedAsync(string definitionCode, CancellationToken ct = default) =>
        Versions.Where(v => v.WorkflowDefinition.Code == definitionCode && v.Status == WorkflowVersionStatus.PUBLISHED)
            .OrderByDescending(v => v.VersionNumber).FirstOrDefaultAsync(ct);

    /// <summary>Newest published version of the default definition (IsDefault, or the seeded STANDARD_KYC if none is flagged).</summary>
    public async Task<WorkflowVersion?> GetDefaultPublishedAsync(CancellationToken ct = default)
    {
        var flagged = await Versions.Where(v => v.WorkflowDefinition.IsDefault && v.Status == WorkflowVersionStatus.PUBLISHED)
            .OrderByDescending(v => v.VersionNumber).FirstOrDefaultAsync(ct);
        if (flagged is not null) return flagged;
        if (await db.WorkflowDefinitions.AnyAsync(d => d.IsDefault, ct)) return null; // an explicit default exists but has nothing published
        return await GetActivePublishedAsync(Services.Workflow.DefaultWorkflow.Code, ct);
    }

    public Task<List<WorkflowDefinition>> GetDefinitionsAsync(CancellationToken ct = default) =>
        db.WorkflowDefinitions.Include(d => d.Versions).OrderBy(d => d.Name).ToListAsync(ct);

    public Task<WorkflowDefinition?> GetDefinitionByIdAsync(Guid id, CancellationToken ct = default) =>
        db.WorkflowDefinitions.Include(d => d.Versions).FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task<WorkflowVersion?> GetLatestVersionAsync(Guid definitionId, CancellationToken ct = default) =>
        Versions.Where(v => v.WorkflowDefinitionId == definitionId).OrderByDescending(v => v.VersionNumber).FirstOrDefaultAsync(ct);

    public Task<bool> HasPublishedAsync(Guid definitionId, CancellationToken ct = default) =>
        db.WorkflowVersions.AnyAsync(v => v.WorkflowDefinitionId == definitionId && v.Status == WorkflowVersionStatus.PUBLISHED, ct);

    public void AddDefinition(WorkflowDefinition definition) => db.WorkflowDefinitions.Add(definition);

    public void ReplaceRequirements(WorkflowVersion version, IEnumerable<WorkflowDocumentRequirement> requirements)
    {
        db.WorkflowRequirements.RemoveRange(version.Requirements.ToList());
        version.Requirements.Clear();
        foreach (var r in requirements)
        {
            r.WorkflowVersionId = version.Id;
            db.WorkflowRequirements.Add(r); // explicit Add: entities with pre-set keys must be inserted, not guessed as updates
        }
    }

    public Task<WorkflowVersion?> GetVersionAsync(Guid versionId, CancellationToken ct = default) =>
        Versions.FirstOrDefaultAsync(v => v.Id == versionId, ct);

    public Task<WorkflowVersion?> GetDraftAsync(Guid definitionId, CancellationToken ct = default) =>
        Versions.FirstOrDefaultAsync(v => v.WorkflowDefinitionId == definitionId && v.Status == WorkflowVersionStatus.DRAFT, ct);

    public Task<List<WorkflowVersion>> GetVersionsAsync(string? definitionCode, CancellationToken ct = default) =>
        db.WorkflowVersions.AsNoTracking().Include(v => v.WorkflowDefinition)
            .Where(v => definitionCode == null || v.WorkflowDefinition.Code == definitionCode)
            .OrderByDescending(v => v.WorkflowDefinition.Code).ThenByDescending(v => v.VersionNumber).ToListAsync(ct);

    public Task<WorkflowDefinition?> GetDefinitionAsync(string code, CancellationToken ct = default) =>
        db.WorkflowDefinitions.FirstOrDefaultAsync(d => d.Code == code, ct);

    public async Task<int> GetMaxVersionNumberAsync(Guid definitionId, CancellationToken ct = default) =>
        await db.WorkflowVersions.Where(v => v.WorkflowDefinitionId == definitionId).MaxAsync(v => (int?)v.VersionNumber, ct) ?? 0;

    public Task<int> CountSessionsAsync(Guid versionId, CancellationToken ct = default) =>
        db.KycSessions.CountAsync(s => s.WorkflowVersionId == versionId, ct);

    public void AddVersion(WorkflowVersion version) => db.WorkflowVersions.Add(version);
    public void RemoveVersion(WorkflowVersion version) => db.WorkflowVersions.Remove(version);
    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}

public sealed class AuditLogRepository(KycDbContext db) : IAuditLogRepository
{
    public void Add(AdminAuditLog entry) => db.AdminAuditLogs.Add(entry);

    public async Task<(List<AdminAuditLog> Items, int Total)> SearchAsync(string? entityType, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.AdminAuditLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(entityType)) q = q.Where(a => a.EntityType == entityType);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(a => a.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }

    public Task<List<AdminAuditLog>> GetForEntitiesAsync(string entityType, IReadOnlyCollection<string> entityIds, CancellationToken ct = default) =>
        db.AdminAuditLogs.AsNoTracking()
            .Where(a => a.EntityType == entityType && a.EntityId != null && entityIds.Contains(a.EntityId))
            .OrderBy(a => a.Id).ToListAsync(ct);
}

public sealed class ReviewRepository(KycDbContext db) : IReviewRepository
{
    public void Add(ReviewRecord record) => db.ReviewRecords.Add(record);

    public Task<List<ReviewRecord>> GetForSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        db.ReviewRecords.AsNoTracking().Where(r => r.KycSessionId == sessionId).OrderBy(r => r.CreatedAt).ToListAsync(ct);

    public async Task<(List<KycSession> Items, int Total)> QueueAsync(ReviewStatus status, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.KycSessions.AsNoTracking().Where(s => s.ReviewStatus == status);
        // Oldest waiting first for the work queue; newest first for decided sessions.
        q = status is ReviewStatus.PENDING or ReviewStatus.INFO_REQUESTED
            ? q.OrderBy(s => s.CompletedAt ?? s.UpdatedAt)
            : q.OrderByDescending(s => s.UpdatedAt);
        var total = await q.CountAsync(ct);
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }
}

public sealed class UserRepository(KycDbContext db) : IUserRepository
{
    public Task<User?> FindByUserNameAsync(string userName, CancellationToken ct = default)
    {
        var normalized = userName.Trim().ToUpperInvariant();
        return db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.NormalizedUserName == normalized, ct);
    }

    public Task<User?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role).FirstOrDefaultAsync(u => u.Id == id, ct);

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}
