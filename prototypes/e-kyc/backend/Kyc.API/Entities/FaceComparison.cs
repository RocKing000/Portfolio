using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

/// <summary>
/// Where the portrait of one submitted identity document was looked for and what was found. A reference only: the document
/// evidence id, hash and location identify the photograph; no crop, landmark or embedding is ever stored. A portrait found here
/// says nothing about whether the document is genuine.
/// </summary>
public class DocumentPortrait
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    /// <summary>Requirement key, or "DOCUMENT" for a single-document session.</summary>
    [MaxLength(64)] public required string DocumentKey { get; set; }
    [MaxLength(32)] public required string DocumentType { get; set; }
    /// <summary>Hash of the exact page images and the extractor version: the same input is never measured twice.</summary>
    [MaxLength(64)] public required string SourceKey { get; set; }
    /// <summary>The page the portrait was found on; null when none was found.</summary>
    public Guid? PortraitEvidenceId { get; set; }
    [MaxLength(64)] public string? PortraitEvidenceSha256 { get; set; }
    [MaxLength(24)] public required string Status { get; set; }
    [MaxLength(48)] public string? ReasonCode { get; set; }
    [MaxLength(32)] public string? DetectorId { get; set; }
    [MaxLength(48)] public string? ExtractorVersion { get; set; }
    /// <summary>Evidence ids of every page that was examined, comma separated, so a "not found" still says where it looked.</summary>
    [MaxLength(200)] public string PageEvidenceRefs { get; set; } = "";
    /// <summary>x, y, width, height of the photograph as fractions of the rectified upright page; null when none was found.</summary>
    [MaxLength(64)] public string? Region { get; set; }
    /// <summary>Version of the type-specific rules and thresholds the page was measured with.</summary>
    [MaxLength(48)] public string? ConfigurationVersion { get; set; }
    [MaxLength(200)] public string? QualityCodes { get; set; }
    [MaxLength(96)] public string? CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public IReadOnlyList<Guid> Pages() => PageEvidenceRefs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToList();
}

/// <summary>
/// One document portrait compared with one selfie. Every submitted document gets its own row, whatever the result.
/// Written only by the backend policy; there is no way for a client or reviewer to set or change a score or outcome.
/// </summary>
public class FaceComparison
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    [MaxLength(64)] public required string DocumentKey { get; set; }
    [MaxLength(32)] public required string DocumentType { get; set; }
    public Guid? PortraitId { get; set; }
    public Guid? DocumentEvidenceId { get; set; }
    [MaxLength(64)] public string? DocumentEvidenceSha256 { get; set; }
    public Guid? SelfieEvidenceId { get; set; }
    [MaxLength(64)] public string? SelfieEvidenceSha256 { get; set; }
    [MaxLength(24)] public required string Outcome { get; set; }
    [MaxLength(48)] public required string ReasonCode { get; set; }
    /// <summary>Cosine similarity when an approved model produced one. Not a probability.</summary>
    public double? Score { get; set; }
    public double? Threshold { get; set; }
    [MaxLength(64)] public string? ThresholdVersion { get; set; }
    [MaxLength(64)] public string? ModelId { get; set; }
    [MaxLength(32)] public string? ModelVersion { get; set; }
    [MaxLength(32)] public required string PolicyVersion { get; set; }
    [MaxLength(32)] public required string ContractVersion { get; set; }
    /// <summary>Null after a technical failure, so that it can be run again.</summary>
    [MaxLength(64)] public string? IdempotencyKey { get; set; }
    public bool IsCurrent { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
}
