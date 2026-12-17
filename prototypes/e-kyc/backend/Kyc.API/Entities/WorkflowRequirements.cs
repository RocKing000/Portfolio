using System.ComponentModel.DataAnnotations;
using Kyc.API.Models;

namespace Kyc.API.Entities;

/// <summary>One document an applicant must present, defined per workflow version. Immutable once the version is published.</summary>
public class WorkflowDocumentRequirement : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid WorkflowVersionId { get; set; }
    public WorkflowVersion WorkflowVersion { get; set; } = null!;
    /// <summary>Stable identifier inside the version (for example AADHAAR_ID). Unique per version.</summary>
    [MaxLength(64)] public required string Key { get; set; }
    [MaxLength(120)] public required string Name { get; set; }
    public RequiredDocumentType DocumentType { get; set; }
    public bool IsRequired { get; set; } = true;
    public int DisplayOrder { get; set; }
    [MaxLength(500)] public string? Instructions { get; set; }
    /// <summary>Requirements sharing a group are alternatives: completing one satisfies the group.</summary>
    [MaxLength(64)] public string? AlternativeGroup { get; set; }
    /// <summary>Optional overrides of the station confidence/quality minimums; never below the platform floor.</summary>
    public decimal? MinOcrConfidence { get; set; }
    public decimal? MinImageQuality { get; set; }
    public bool RecaptureAllowed { get; set; } = true;
    public int MaxAttempts { get; set; } = 2;
    /// <summary>Document-specific OCR profile; must equal a catalogue document type (or the same as DocumentType).</summary>
    [MaxLength(32)] public required string OcrProfile { get; set; }
    /// <summary>JSON array of field names that must be extracted.</summary>
    [MaxLength(1024)] public string? RequiredFieldsJson { get; set; }
    /// <summary>STANDARD or ALWAYS_MANUAL_REVIEW. Security, masking and expiry rules cannot be configured away.</summary>
    [MaxLength(32)] public required string ValidationPolicy { get; set; }
    public ICollection<WorkflowRequirementSide> Sides { get; set; } = new List<WorkflowRequirementSide>();
}

/// <summary>A side or page of a requirement (FRONT, BACK, INFO_PAGE ...).</summary>
public class WorkflowRequirementSide : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid RequirementId { get; set; }
    public WorkflowDocumentRequirement Requirement { get; set; } = null!;
    [MaxLength(32)] public required string SideKey { get; set; }
    [MaxLength(80)] public required string Label { get; set; }
    [MaxLength(300)] public string? Instruction { get; set; }
    public int Sequence { get; set; }
    public bool IsRequired { get; set; } = true;
}

/// <summary>Per-session progress of one requirement side. Independent evidence, attempts and status per row.</summary>
public class SessionRequirementProgress : AuditableEntity
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public KycSession KycSession { get; set; } = null!;
    [MaxLength(64)] public required string RequirementKey { get; set; }
    [MaxLength(32)] public required string SideKey { get; set; }
    /// <summary>Expected type taken from the session snapshot when the row was created.</summary>
    [MaxLength(32)] public required string ExpectedDocumentType { get; set; }
    public RequirementSideStatus Status { get; set; } = RequirementSideStatus.PENDING;
    public int AttemptsUsed { get; set; }
    public Guid? CurrentEvidenceId { get; set; }
    /// <summary>Null on a legacy requirement. On an identified route: the selection this row belongs to (a replacement resets it).</summary>
    public Guid? RouteSelectionId { get; set; }
    [MaxLength(64)] public string? LastReasonCode { get; set; }
}
