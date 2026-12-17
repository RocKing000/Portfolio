using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

/// <summary>
/// One server-made decision that an applicant's document is of a given type, for one requirement of one session. Selections form
/// a single linear chain per (session, requirement): Seq 1 is the root, each later selection supersedes the one before it
/// (PrevSeq = Seq - 1). The current selection is the one with the highest Seq. Append-only: a selection is never edited;
/// "superseded" simply means a later one exists. The database enforces one root, one successor, no forks, no cycles and the
/// same session/requirement down the chain (see the migration).
/// </summary>
public class DocumentRouteSelection
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    [MaxLength(64)] public required string RequirementKey { get; set; }
    public int Seq { get; set; }
    public int? PrevSeq { get; set; }
    public Guid? SupersedesSelectionId { get; set; }
    [MaxLength(32)] public required string DocumentType { get; set; }
    /// <summary>The completed IDENTIFIED attempt that established this selection. One attempt establishes at most one selection.</summary>
    public Guid IdentificationAttemptId { get; set; }
    /// <summary>The primary-page evidence, promoted from neutral intake when this selection was created.</summary>
    public Guid PrimaryEvidenceId { get; set; }
    [MaxLength(40)] public required string Operation { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One attempt to identify one evidence image. Append-only; several attempts per evidence are allowed (retries after a technical
/// failure), but at most one is completed. A completed attempt carries an outcome; a technical failure carries a failure code and
/// never an identification. <see cref="Id"/> is the request id sent to the processing service, so a request can be recorded once.
/// </summary>
public class DocumentIdentificationAttempt
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    [MaxLength(64)] public required string RequirementKey { get; set; }
    public Guid EvidenceId { get; set; }
    [MaxLength(64)] public required string EvidenceSha256 { get; set; }
    public int AttemptSeq { get; set; }
    [MaxLength(40)] public required string Operation { get; set; }
    /// <summary>The route selection in force when the attempt was made (null for an intake or replacement with no current selection).</summary>
    public Guid? ContextSelectionId { get; set; }
    public bool IsCompleted { get; set; }
    [MaxLength(40)] public string? Outcome { get; set; }
    [MaxLength(40)] public string? TechnicalFailure { get; set; }
    [MaxLength(32)] public string? DocumentType { get; set; }
    [MaxLength(32)] public string? PageRole { get; set; }
    [MaxLength(24)] public string? TypeBasis { get; set; }
    [MaxLength(40)] public string? RoleBasis { get; set; }
    public decimal? Confidence { get; set; }
    [MaxLength(64)] public string? CatalogueVersion { get; set; }
    [MaxLength(64)] public string? RuleSetVersion { get; set; }
    [MaxLength(64)] public string? PolicyVersion { get; set; }
    public bool PolicyCalibrated { get; set; }
    [MaxLength(64)] public string? Provider { get; set; }
    [MaxLength(64)] public required string SnapshotHash { get; set; }
    [MaxLength(64)] public required string RouteCatalogueVersion { get; set; }
    [MaxLength(64)] public required string RouteCatalogueHash { get; set; }
    /// <summary>SHA-256 of the signed request body (the evidence image itself is referenced by <see cref="EvidenceId"/>).</summary>
    [MaxLength(64)] public string? RequestBodySha256 { get; set; }
    [MaxLength(64)] public string? RequestNonce { get; set; }
    /// <summary>The response MAC that was verified before this outcome was accepted. Null for a technical failure.</summary>
    [MaxLength(64)] public string? ResponseMac { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The committed result of one idempotent capture request. Append-only.</summary>
public class CaptureRequest
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    [MaxLength(64)] public required string IdempotencyKey { get; set; }
    [MaxLength(64)] public required string RequestHash { get; set; }
    [MaxLength(40)] public required string Operation { get; set; }
    public Guid? EvidenceId { get; set; }
    public Guid? RouteSelectionId { get; set; }
    public int ResponseStatus { get; set; }
    [MaxLength(4000)] public string? ResponseJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
