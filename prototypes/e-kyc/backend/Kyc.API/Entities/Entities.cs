using System.ComponentModel.DataAnnotations;
using Kyc.API.Models;

namespace Kyc.API.Entities;

public abstract class AuditableEntity
{
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// identity

public class User : AuditableEntity
{
    public Guid Id { get; set; }
    [MaxLength(64)] public required string UserName { get; set; }
    [MaxLength(64)] public required string NormalizedUserName { get; set; }
    [MaxLength(128)] public required string DisplayName { get; set; }
    /// <summary>
    /// The person this account belongs to (for example an employee number), recorded by whoever provisions accounts. Two
    /// accounts of one person carry the same value. Written once, never changed. Unknown (null) means independence from
    /// another account cannot be established.
    /// </summary>
    [MaxLength(64)] public string? PersonReference { get; set; }
    [MaxLength(512)] public required string PasswordHash { get; set; }
    /// <summary>Rotated on logout / password change; tokens carrying an old stamp are rejected.</summary>
    [MaxLength(64)] public required string SecurityStamp { get; set; }
    public bool IsActive { get; set; } = true;
    public int FailedLoginCount { get; set; }
    public DateTimeOffset? LockoutEndsAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public ICollection<UserRole> UserRoles { get; set; } = new List<UserRole>();
}

public class Role : AuditableEntity
{
    public Guid Id { get; set; }
    [MaxLength(64)] public required string Name { get; set; }
    [MaxLength(256)] public string? Description { get; set; }
    public ICollection<UserRole> UserRoles { get; set; } = new List<UserRole>();
}

public class UserRole
{
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid RoleId { get; set; }
    public Role Role { get; set; } = null!;
    public DateTimeOffset AssignedAt { get; set; }
}

// workflow

public class WorkflowDefinition : AuditableEntity
{
    public Guid Id { get; set; }
    [MaxLength(64)] public required string Code { get; set; }
    [MaxLength(128)] public required string Name { get; set; }
    [MaxLength(512)] public string? Description { get; set; }
    /// <summary>New sessions use the published version of the default definition.</summary>
    public bool IsDefault { get; set; }
    public ICollection<WorkflowVersion> Versions { get; set; } = new List<WorkflowVersion>();
}

/// <summary>A configuration version. Once PUBLISHED it is immutable.</summary>
public class WorkflowVersion : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowDefinitionId { get; set; }
    public WorkflowDefinition WorkflowDefinition { get; set; } = null!;
    public int VersionNumber { get; set; }
    public WorkflowVersionStatus Status { get; set; }
    [MaxLength(512)] public string? Notes { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public Guid? PublishedByUserId { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public Guid? BasedOnVersionId { get; set; }
    /// <summary>False = legacy single-document capture (no requirement rows). True = requirement-driven capture.</summary>
    public bool UsesRequirements { get; set; }
    /// <summary>Null/NONE: capture is not identified by the server. IDENTIFY_AND_ROUTE: the applicant submits a page and the server
    /// identifies the document. Separate from the requirement kind and from <see cref="CompatibilityContract"/>.</summary>
    [MaxLength(24)] public string? RoutingMode { get; set; }
    /// <summary>Names a behavioural contract (for example any-supported-default/2) so that code does not depend on version numbers.</summary>
    [MaxLength(64)] public string? CompatibilityContract { get; set; }
    public ICollection<WorkflowStation> Stations { get; set; } = new List<WorkflowStation>();
    public ICollection<WorkflowDocumentRequirement> Requirements { get; set; } = new List<WorkflowDocumentRequirement>();
}

/// <summary>One of the six fixed stations inside a version. Key and sequence are not editable.</summary>
public class WorkflowStation : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowVersionId { get; set; }
    public WorkflowVersion WorkflowVersion { get; set; } = null!;
    public StationKey StationKey { get; set; }
    public int Sequence { get; set; }
    public StationConfiguration Configuration { get; set; } = null!;
}

public class StationConfiguration : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowStationId { get; set; }
    public WorkflowStation WorkflowStation { get; set; } = null!;
    [MaxLength(80)] public required string Title { get; set; }
    [MaxLength(500)] public required string Instructions { get; set; }
    public bool IsEnabled { get; set; } = true;
    public CaptureType CaptureType { get; set; }
    public bool RequireBackSide { get; set; }
    public bool OcrEnabled { get; set; }
    public bool FraudCheckEnabled { get; set; }
    public bool FaceMatchEnabled { get; set; }
    public bool LivenessEnabled { get; set; }
    public decimal MinConfidence { get; set; }
    public decimal LivenessThreshold { get; set; }
    public int MaxRetries { get; set; }
    public int TimeoutSeconds { get; set; }
    public FailureAction FailureAction { get; set; }
    public bool AlwaysRequireManualReview { get; set; }
}

// sessions

public class KycSession : AuditableEntity
{
    /// <summary>True for sessions created under the final-decision purge rule; earlier sessions are never purged by it.</summary>
    public bool RawPurgeOnDecision { get; set; }
    public Guid Id { get; set; }
    [MaxLength(32)] public required string Reference { get; set; }
    public Guid WorkflowVersionId { get; set; }
    public WorkflowVersion WorkflowVersion { get; set; } = null!;
    public int WorkflowVersionNumber { get; set; }
    /// <summary>Immutable copy of the station configuration taken when the session was created.</summary>
    public required string ConfigurationSnapshotJson { get; set; }
    /// <summary>Mutable per-station runtime progress (status, attempts, timestamps).</summary>
    public required string StationProgressJson { get; set; }
    public SessionStatus Status { get; set; }
    public StationKey CurrentStation { get; set; }
    public VerificationOutcome Outcome { get; set; }
    public int ProgressPercent { get; set; }
    public bool ManualReviewRequired { get; set; }
    /// <summary>Human review state; PENDING while the session sits in the review queue.</summary>
    public ReviewStatus ReviewStatus { get; set; } = ReviewStatus.NOT_REQUIRED;
    [MaxLength(32)] public string? DocumentType { get; set; }
    [MaxLength(256)] public string? StatusMessage { get; set; }
    [MaxLength(128)] public required string AccessTokenHash { get; set; }
    [MaxLength(64)] public string? ClientIp { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = [];
    public ICollection<KycSessionEvent> Events { get; set; } = new List<KycSessionEvent>();
    public ICollection<CapturedEvidence> Evidence { get; set; } = new List<CapturedEvidence>();
    public ICollection<VerificationResult> VerificationResults { get; set; } = new List<VerificationResult>();
    public ICollection<ReviewRecord> ReviewRecords { get; set; } = new List<ReviewRecord>();
}

public class KycSessionEvent
{
    public long Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public KycEventType EventType { get; set; }
    public StationKey? Station { get; set; }
    [MaxLength(512)] public string? Message { get; set; }
    /// <summary>Metadata only; never document content or images.</summary>
    public string? DataJson { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>Metadata + protected storage reference for a captured image. No binary data in SQL.</summary>
public class CapturedEvidence
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public EvidenceType EvidenceType { get; set; }
    /// <summary>Relative, server-generated key inside the storage root. Never exposed via the public API.</summary>
    [MaxLength(260)] public required string StorageKey { get; set; }
    [MaxLength(32)] public required string ContentType { get; set; }
    public long SizeBytes { get; set; }
    [MaxLength(64)] public required string Sha256 { get; set; }
    /// <summary>Null for legacy captures.</summary>
    [MaxLength(64)] public string? RequirementKey { get; set; }
    [MaxLength(32)] public string? SideKey { get; set; }
    /// <summary>Null for legacy captures. For an identified route: the selection this page belongs to.</summary>
    public Guid? RouteSelectionId { get; set; }
    public Guid? IdentificationAttemptId { get; set; }
    public int Attempt { get; set; }
    public bool IsCurrent { get; set; } = true;
    public DateTimeOffset CapturedAt { get; set; }
    /// <summary>Set when the image file was destroyed (controlled deletion or retention purge). Metadata is kept.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
    [MaxLength(64)] public string? DeletedBy { get; set; }
    [MaxLength(256)] public string? DeletionReason { get; set; }
}

public class VerificationResult
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public StationKey Station { get; set; }
    public CheckType CheckType { get; set; }
    public CheckStatus Status { get; set; }
    public decimal? Score { get; set; }
    public decimal? Threshold { get; set; }
    public bool IsMock { get; set; }
    public int Attempt { get; set; }
    public bool IsCurrent { get; set; } = true;
    [MaxLength(256)] public string? Summary { get; set; }
    /// <summary>Provider response (synthetic in Phase 1).</summary>
    public string? ResultJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class AdminAuditLog
{
    public long Id { get; set; }
    public Guid? UserId { get; set; }
    [MaxLength(64)] public required string UserName { get; set; }
    [MaxLength(64)] public required string Action { get; set; }
    [MaxLength(64)] public required string EntityType { get; set; }
    [MaxLength(64)] public string? EntityId { get; set; }
    public string? PreviousValue { get; set; }
    public string? NewValue { get; set; }
    [MaxLength(64)] public string? IpAddress { get; set; }
    public DateTimeOffset Timestamp { get; set; }
}

/// <summary>
/// One reviewer action (comment or decision). Append-only: updates and deletes are rejected by the
/// DbContext and by a database trigger.
/// </summary>
public class ReviewRecord
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    /// <summary>Review round: increments each time the session re-enters the review queue.</summary>
    public int Round { get; set; }
    public ReviewAction Action { get; set; }
    public RecaptureTarget? RecaptureTarget { get; set; }
    /// <summary>Internal reviewer comment (never shown to the applicant).</summary>
    [MaxLength(2000)] public required string Comment { get; set; }
    /// <summary>Message shown to the applicant (REQUEST_INFO only).</summary>
    [MaxLength(256)] public string? ApplicantMessage { get; set; }
    public Guid? ReviewerUserId { get; set; }
    [MaxLength(64)] public required string ReviewerName { get; set; }
    public SessionStatus StatusBefore { get; set; }
    public SessionStatus StatusAfter { get; set; }
    public VerificationOutcome OutcomeBefore { get; set; }
    public VerificationOutcome OutcomeAfter { get; set; }
    [MaxLength(64)] public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// Phase 2: OCR

/// <summary>
/// One document analysis (front + optional back) for one capture attempt. Holds versions, decisions and timings;
/// field values live in <see cref="DocumentOcrField"/> (masked) and, for non-Aadhaar identifiers only, encrypted in
/// <see cref="RestrictedIdentifier"/>.
/// </summary>
public class DocumentOcrResult
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    public int Attempt { get; set; }
    public Guid FrontEvidenceId { get; set; }
    public Guid? BackEvidenceId { get; set; }
    /// <summary>Requirement this analysis belongs to; null for legacy single-document sessions.</summary>
    [MaxLength(64)] public string? RequirementKey { get; set; }
    /// <summary>Null for legacy results. Otherwise the route selection (and identification attempt) this analysis belongs to; a
    /// result of a superseded selection never counts for the current one.</summary>
    public Guid? RouteSelectionId { get; set; }
    public Guid? IdentificationAttemptId { get; set; }
    /// <summary>Stage 5 requirement-level outcome: PASSED | RECAPTURE | REVIEW | FAILED. Null for legacy single-document results.</summary>
    [MaxLength(16)] public string? RequirementOutcome { get; set; }
    /// <summary>JSON array of machine codes explaining <see cref="RequirementOutcome"/> (no values).</summary>
    [MaxLength(1024)] public string? OutcomeReasonsJson { get; set; }
    [MaxLength(32)] public string? DocumentType { get; set; }
    public decimal ClassificationConfidence { get; set; }
    /// <summary>PROCEED | MANUAL_REVIEW | RETRY | REJECT, as recommended by the processing service.</summary>
    [MaxLength(16)] public required string RecommendedAction { get; set; }
    [MaxLength(32)] public required string Engine { get; set; }
    [MaxLength(32)] public required string EngineVersion { get; set; }
    public bool IsMock { get; set; }
    [MaxLength(32)] public required string SchemaVersion { get; set; }
    [MaxLength(32)] public required string CatalogueVersion { get; set; }
    [MaxLength(32)] public required string MaskingPolicyVersion { get; set; }
    /// <summary>JSON arrays of machine codes (no values).</summary>
    [MaxLength(1024)] public string? ReviewReasonsJson { get; set; }
    [MaxLength(1024)] public string? RetryReasonsJson { get; set; }
    [MaxLength(1024)] public string? WarningsJson { get; set; }
    [MaxLength(1024)] public string? RejectReasonsJson { get; set; }
    // Document expiry (rule R1; driving licence only, null for documents without an expiry rule).
    /// <summary>VALID | EXPIRED | UNRESOLVED. EXPIRED is final: a database trigger rejects any change away from it.</summary>
    [MaxLength(16)] public string? ExpiryStatus { get; set; }
    [MaxLength(64)] public string? ExpiryCode { get; set; }
    /// <summary>The end of validity the decision is based on (read by OCR or entered by a reviewer); document metadata.</summary>
    public DateOnly? ExpiryDate { get; set; }
    /// <summary>"Today" in <see cref="ExpiryTimeZone"/> when the decision was taken.</summary>
    public DateOnly? ExpiryEvaluatedOn { get; set; }
    [MaxLength(64)] public string? ExpiryTimeZone { get; set; }
    /// <summary>OCR | system:document-expiry (re-check) | reviewer user name.</summary>
    [MaxLength(64)] public string? ExpiryDecidedBy { get; set; }
    public DateTimeOffset? ExpiryDecidedAt { get; set; }
    /// <summary>Per-side image quality metrics and preprocessing steps (no image content).</summary>
    [MaxLength(2048)] public string? QualityJson { get; set; }
    public int PreprocessMs { get; set; }
    public int OcrMs { get; set; }
    public int ExtractionMs { get; set; }
    public int TotalMs { get; set; }
    public bool IsCurrent { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    [MaxLength(32)] public string? RegistryVersion { get; set; }
    /// <summary>JSON array of codes for optional fields that were unavailable or ambiguous (no values).</summary>
    [MaxLength(2048)] public string? FieldNotesJson { get; set; }
    public ICollection<DocumentOcrField> Fields { get; set; } = new List<DocumentOcrField>();
}

public class DocumentOcrField
{
    public Guid Id { get; set; }
    public Guid DocumentOcrResultId { get; set; }
    public DocumentOcrResult DocumentOcrResult { get; set; } = null!;
    [MaxLength(64)] public required string FieldName { get; set; }
    [MaxLength(80)] public required string Label { get; set; }
    /// <summary>What may be displayed. For the primary identifier this is ALWAYS the masked form.</summary>
    [MaxLength(512)] public string? DisplayValue { get; set; }
    public bool IsPrimaryIdentifier { get; set; }
    public bool IsMasked { get; set; }
    [MaxLength(32)] public required string Sensitivity { get; set; }
    public decimal OcrConfidence { get; set; }
    public decimal ExtractionConfidence { get; set; }
    [MaxLength(16)] public required string Band { get; set; }
    [MaxLength(32)] public required string ValidationStatus { get; set; }
    [MaxLength(64)] public string? ValidationCode { get; set; }
    public bool Required { get; set; }
    [MaxLength(8)] public string? Side { get; set; }
    public int SortOrder { get; set; }
    [MaxLength(64)] public string? CanonicalKey { get; set; }
    /// <summary>USABLE | UNAVAILABLE | AMBIGUOUS. Set by OCR and never changed by a review decision.</summary>
    [MaxLength(16)] public string? FieldStatus { get; set; }
    [MaxLength(16)] public string? Source { get; set; }
    [MaxLength(24)] public string? Reconciliation { get; set; }
    /// <summary>Per-source readings; identification numbers are masked.</summary>
    [MaxLength(2048)] public string? CandidatesJson { get; set; }
    [MaxLength(512)] public string? NotesJson { get; set; }
}

/// <summary>
/// The durable record that a finally decided case must have its raw images, unmasked OCR text and stored identifiers destroyed.
/// Written in the same transaction as the final decision, worked until everything is verifiably gone, and kept afterwards as the
/// record of it. It holds counts and failure codes only, never content.
/// </summary>
public class CasePurge
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    /// <summary>The final outcome that required the purge.</summary>
    public VerificationOutcome Trigger { get; set; }
    public CasePurgeStatus Status { get; set; }
    public DateTimeOffset RequiredAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    /// <summary>When the worker next looks at this record (retry, lease or post-completion check). Null: nothing left to do.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }
    /// <summary>Comma-separated failure codes of the last attempt (no paths, no content).</summary>
    [MaxLength(256)] public string? LastFailure { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>When the later re-check found the case still clean.</summary>
    public DateTimeOffset? VerifiedAt { get; set; }
    public int ImagesDeleted { get; set; }
    public int ValuesDeleted { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = [];
}

/// <summary>
/// Recognised full text of one analysis, AES-256-GCM encrypted. The masked form is kept with the result; the unmasked form
/// (and unmasked source readings) exists only while the case is pending and is deleted with the images.
/// </summary>
public class DocumentOcrText
{
    public Guid Id { get; set; }
    public Guid DocumentOcrResultId { get; set; }
    public DocumentOcrResult DocumentOcrResult { get; set; } = null!;
    public Guid KycSessionId { get; set; }
    public required byte[] KeyId { get; set; }
    public required byte[] MaskedNonce { get; set; }
    public required byte[] MaskedTag { get; set; }
    public required byte[] MaskedCiphertext { get; set; }
    public byte[]? UnmaskedNonce { get; set; }
    public byte[]? UnmaskedTag { get; set; }
    public byte[]? UnmaskedCiphertext { get; set; }
    public DateTimeOffset? UnmaskedPurgedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Full value of a non-Aadhaar primary identifier, AES-256-GCM encrypted (associated data binds it to the OCR result
/// and field). Revealed only through the audited Administrator unmask endpoint; purged with the evidence.
/// </summary>
public class RestrictedIdentifier
{
    public Guid Id { get; set; }
    public Guid DocumentOcrResultId { get; set; }
    public DocumentOcrResult DocumentOcrResult { get; set; } = null!;
    public Guid KycSessionId { get; set; }
    [MaxLength(64)] public required string FieldName { get; set; }
    [MaxLength(32)] public required string DocumentType { get; set; }
    public required byte[] KeyId { get; set; }
    public required byte[] Nonce { get; set; }
    public required byte[] Tag { get; set; }
    public required byte[] Ciphertext { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
