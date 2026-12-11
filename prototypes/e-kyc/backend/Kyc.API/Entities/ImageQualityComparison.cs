using System.ComponentModel.DataAnnotations;

namespace Kyc.API.Entities;

/// <summary>PENDING until both paths have reported or the shadow task has ended without a result. Terminal values never change again.</summary>
public enum ComparisonStatus { PENDING, MATCH, MISMATCH, TASK_FAILED, TASK_TIMED_OUT, EVIDENCE_UNAVAILABLE, NOT_COMPARABLE }

/// <summary>
/// Measurement record for the shadow image-quality run (Phase 2.6). It is an observation, never a KYC decision: nothing
/// reads it to approve, reject, recapture or move a station. One row per (evidence, assessment implementation, configuration).
/// Holds only structured quality numbers and hashes: no image, no OCR text, no identifiers.
/// </summary>
public class ImageQualityComparison
{
    public Guid Id { get; set; }
    public Guid KycSessionId { get; set; }
    public Guid EvidenceId { get; set; }
    /// <summary>SHA-256 of the bytes the synchronous path actually assessed.</summary>
    [MaxLength(64)] public required string EvidenceSha256 { get; set; }
    /// <summary>Versions reported by the processing service when the baseline was recorded.</summary>
    [MaxLength(64)] public required string ImplementationVersion { get; set; }
    [MaxLength(64)] public required string ConfigVersion { get; set; }

    public ComparisonStatus Status { get; set; } = ComparisonStatus.PENDING;
    /// <summary>Safe machine code explaining the status (for example EVIDENCE_HASH_CHANGED, VERSION_MISMATCH, PROCESSING_UNAVAILABLE).</summary>
    [MaxLength(64)] public string? StatusCode { get; set; }
    public Guid? ShadowTaskId { get; set; }

    /// <summary>ImageQualityResultV1 as produced by the synchronous path.</summary>
    public required string BaselineJson { get; set; }
    public string? ShadowJson { get; set; }
    /// <summary>Field-level differences, only when Status is MISMATCH.</summary>
    public string? DifferencesJson { get; set; }
    [MaxLength(64)] public string? ShadowEvidenceSha256 { get; set; }
    [MaxLength(64)] public string? ShadowImplementationVersion { get; set; }
    [MaxLength(64)] public string? ShadowConfigVersion { get; set; }

    public DateTimeOffset BaselineStartedAt { get; set; }
    public DateTimeOffset BaselineCompletedAt { get; set; }
    public int BaselineDurationMs { get; set; }
    public DateTimeOffset? ShadowStartedAt { get; set; }
    public DateTimeOffset? ShadowCompletedAt { get; set; }
    public int? ShadowDurationMs { get; set; }
    /// <summary>Time the shadow task waited in the queue before its (final) execution started.</summary>
    public int? QueueDelayMs { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ComparedAt { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = [];
}
