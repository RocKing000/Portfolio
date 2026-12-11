using Kyc.API.Entities;
using Kyc.API.Models;

namespace Kyc.API.Interfaces;

public interface IKycSessionRepository
{
    Task<KycSession?> GetAsync(Guid id, CancellationToken ct = default);
    void Add(KycSession session);
    void AddEvents(IEnumerable<KycSessionEvent> events);
    void AddEvidence(CapturedEvidence evidence);
    void AddResults(IEnumerable<VerificationResult> results);
    Task<CapturedEvidence?> GetCurrentEvidenceAsync(Guid sessionId, EvidenceType type, CancellationToken ct = default);
    Task<List<CapturedEvidence>> GetEvidenceAsync(Guid sessionId, CancellationToken ct = default);
    /// <summary>Tracked evidence rows (for deletion).</summary>
    Task<List<CapturedEvidence>> GetEvidenceForUpdateAsync(Guid sessionId, CancellationToken ct = default);
    Task SupersedeEvidenceAsync(Guid sessionId, EvidenceType type, CancellationToken ct = default);
    /// <summary>Supersedes only the current evidence of one requirement side (never another requirement's evidence).</summary>
    Task SupersedeEvidenceAsync(Guid sessionId, string requirementKey, string sideKey, CancellationToken ct = default);
    Task<CapturedEvidence?> GetCurrentRequirementEvidenceAsync(Guid sessionId, string requirementKey, string sideKey, CancellationToken ct = default);
    Task<CapturedEvidence?> GetEvidenceAsync(Guid sessionId, Guid evidenceId, CancellationToken ct = default);
    /// <summary>Tracked progress rows of a session (rows added in this unit of work included).</summary>
    Task<List<SessionRequirementProgress>> GetProgressAsync(Guid sessionId, CancellationToken ct = default);
    void AddProgress(IEnumerable<SessionRequirementProgress> rows);
    void AddExpiredPurge(ExpiredEvidencePurge purge);
    /// <summary>Drops rows that were added but not saved (after a unique-index race lost to a concurrent initialiser).</summary>
    void DiscardProgress(IEnumerable<SessionRequirementProgress> rows);
    /// <summary>Forces the session row into the next UPDATE so its RowVersion check serialises concurrent captures.</summary>
    void TouchSession(KycSession session);
    Task SupersedeResultsAsync(Guid sessionId, StationKey station, CancellationToken ct = default);
    Task<List<KycSessionEvent>> GetEventsAsync(Guid sessionId, CancellationToken ct = default);
    Task<List<VerificationResult>> GetResultsAsync(Guid sessionId, bool currentOnly, CancellationToken ct = default);
    Task<(List<KycSession> Items, int Total)> SearchAsync(SessionStatus? status, string? search, int page, int pageSize, CancellationToken ct = default);
    IQueryable<KycSession> Query();
    Task SaveChangesAsync(CancellationToken ct = default);
}

public interface IWorkflowRepository
{
    Task<WorkflowVersion?> GetActivePublishedAsync(string definitionCode, CancellationToken ct = default);
    Task<WorkflowVersion?> GetDefaultPublishedAsync(CancellationToken ct = default);
    Task<List<WorkflowDefinition>> GetDefinitionsAsync(CancellationToken ct = default);
    Task<WorkflowDefinition?> GetDefinitionByIdAsync(Guid id, CancellationToken ct = default);
    Task<WorkflowVersion?> GetLatestVersionAsync(Guid definitionId, CancellationToken ct = default);
    Task<bool> HasPublishedAsync(Guid definitionId, CancellationToken ct = default);
    void AddDefinition(WorkflowDefinition definition);
    /// <summary>Replaces the requirement rows of a draft (old rows deleted, new rows inserted).</summary>
    void ReplaceRequirements(WorkflowVersion version, IEnumerable<WorkflowDocumentRequirement> requirements);
    Task<WorkflowVersion?> GetVersionAsync(Guid versionId, CancellationToken ct = default);
    Task<WorkflowVersion?> GetDraftAsync(Guid definitionId, CancellationToken ct = default);
    Task<List<WorkflowVersion>> GetVersionsAsync(string? definitionCode, CancellationToken ct = default);
    Task<WorkflowDefinition?> GetDefinitionAsync(string code, CancellationToken ct = default);
    Task<int> GetMaxVersionNumberAsync(Guid definitionId, CancellationToken ct = default);
    Task<int> CountSessionsAsync(Guid versionId, CancellationToken ct = default);
    void AddVersion(WorkflowVersion version);
    void RemoveVersion(WorkflowVersion version);
    Task SaveChangesAsync(CancellationToken ct = default);
}

public interface IAuditLogRepository
{
    void Add(AdminAuditLog entry);
    Task<(List<AdminAuditLog> Items, int Total)> SearchAsync(string? entityType, int page, int pageSize, CancellationToken ct = default);
    Task<List<AdminAuditLog>> GetForEntitiesAsync(string entityType, IReadOnlyCollection<string> entityIds, CancellationToken ct = default);
}

public interface IReviewRepository
{
    void Add(ReviewRecord record);
    Task<List<ReviewRecord>> GetForSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task<(List<KycSession> Items, int Total)> QueueAsync(ReviewStatus status, int page, int pageSize, CancellationToken ct = default);
}

public interface IUserRepository
{
    Task<User?> FindByUserNameAsync(string userName, CancellationToken ct = default);
    Task<User?> GetAsync(Guid id, CancellationToken ct = default);
    Task SaveChangesAsync(CancellationToken ct = default);
}
