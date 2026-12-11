using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

/// <summary>
/// One face-match evaluation of a session's passport portrait against its selfie. Decision metadata only: no image, crop,
/// landmark, embedding or similarity is stored. The outcome is written by the backend policy, never accepted from a client.
/// </summary>
public class FaceMatchAttempt
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    /// <summary>Evidence the portrait was taken from (null when no passport page was available).</summary>
    public Guid? PassportEvidenceId { get; set; }
    public Guid? SelfieEvidenceId { get; set; }
    /// <summary>SHA-256 of the evidence content at read time; ties the decision to exactly these images.</summary>
    [MaxLength(64)] public string? PassportEvidenceSha256 { get; set; }
    [MaxLength(64)] public string? SelfieEvidenceSha256 { get; set; }
    /// <summary>Hash of (session, OCR result, passport/selfie evidence, policy). Unique; null for PROCESSING_ERROR so it can be retried.</summary>
    [MaxLength(64)] public string? IdempotencyKey { get; set; }
    [MaxLength(24)] public required string Outcome { get; set; }
    /// <summary>JSON array of reason codes.</summary>
    [MaxLength(512)] public string? ReasonCodesJson { get; set; }
    [MaxLength(16)] public string? RecaptureTarget { get; set; }
    [MaxLength(32)] public required string PolicyVersion { get; set; }
    [MaxLength(32)] public required string ContractVersion { get; set; }
    [MaxLength(32)] public string? DetectorId { get; set; }
    /// <summary>Null while no embedding model exists.</summary>
    [MaxLength(64)] public string? ModelId { get; set; }
    [MaxLength(32)] public string? ModelVersion { get; set; }
    public bool ModelAvailable { get; set; }
    public bool ThresholdCalibrated { get; set; }
    public int? DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
