using Kyc.API.Models;

namespace Kyc.API.DTOs;

/// <summary>
/// Applicant view of a requirements session, computed by the server from the session's own snapshot and progress rows.
/// Nothing here exposes storage keys or paths, OCR text, identifiers or biometric data; <c>EvidenceId</c> is an opaque reference.
/// </summary>
public sealed record RequirementsOverviewDto(
    bool UsesRequirements,
    /// <summary>Document Capture is the active station, so captures are accepted.</summary>
    bool CaptureOpen,
    /// <summary>Every mandatory requirement is complete (or made unnecessary by an alternative).</summary>
    bool Satisfied,
    /// <summary>A mandatory requirement can no longer be completed and no alternative is left.</summary>
    bool Blocked,
    int PercentComplete,
    RequirementNextActionDto? Next,
    IReadOnlyList<RequirementItemDto> Requirements)
{
    public static RequirementsOverviewDto Legacy { get; } = new(false, false, false, false, 0, null, []);
}

public sealed record RequirementNextActionDto(string RequirementKey, string RequirementName, string SideKey, string SideLabel, bool IsRecapture, bool IsOptional = false);

public sealed record RequirementItemDto(
    string Key,
    string Name,
    RequiredDocumentType DocumentType,
    int Order,
    bool IsRequired,
    string? AlternativeGroup,
    string? Instructions,
    /// <summary>NOT_STARTED, IN_PROGRESS, COMPLETE, NEEDS_RECAPTURE, FAILED, NOT_NEEDED or SKIPPED.</summary>
    string State,
    bool RecaptureAllowed,
    int MaxAttempts,
    bool IsCurrent,
    IReadOnlyList<RequirementSideDto> Sides,
    /// <summary>The server allows the applicant to skip this optional requirement (or its optional group) right now.</summary>
    bool CanSkip = false,
    /// <summary>Stage 5, from the server's stored analysis of the current evidence: NOT_CAPTURED, CAPTURING, CAPTURED, PROCESSING, VALIDATED, MANUAL_REVIEW, RECAPTURE_REQUIRED, FAILED, SKIPPED or NOT_NEEDED.</summary>
    string ProcessingStatus = "NOT_CAPTURED",
    /// <summary>Machine codes explaining the processing status (no values).</summary>
    IReadOnlyList<string>? ProcessingReasons = null);

public sealed record RequirementSideDto(
    string SideKey,
    string Label,
    string? Instruction,
    int Sequence,
    bool IsRequired,
    RequirementSideStatus Status,
    int AttemptsUsed,
    int RemainingAttempts,
    bool CanCapture,
    bool IsRecapture,
    string? RefusalCode,
    string? RefusalMessage,
    Guid? EvidenceId,
    string? LastReasonCode);

public sealed record RequirementCaptureResultDto(SessionStateDto Session, RequirementsOverviewDto Requirements);
