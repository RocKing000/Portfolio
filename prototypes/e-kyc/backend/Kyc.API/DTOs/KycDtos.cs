using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Kyc.API.Models;

namespace Kyc.API.DTOs;

public sealed record StartSessionRequest(
    [MaxLength(128)] string? CameraLabel,
    [Range(0, 32)] int? CameraCount,
    [MaxLength(16)] string? FacingMode,
    [Range(0, 10000)] int? Width,
    [Range(0, 10000)] int? Height);

public sealed record CancelSessionRequest([MaxLength(200)] string? Reason);

public sealed record StationStateDto(
    StationKey Key,
    int Sequence,
    string Title,
    string Instructions,
    bool IsEnabled,
    StationStatus Status,
    CaptureType CaptureType,
    bool RequireBackSide,
    bool OcrEnabled,
    bool FaceMatchEnabled,
    bool LivenessEnabled,
    int RetriesUsed,
    int MaxRetries,
    int TimeoutSeconds,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? Message);

/// <summary>The authoritative workflow state returned to the client after every operation.</summary>
public sealed record SessionStateDto(
    Guid Id,
    string Reference,
    SessionStatus Status,
    VerificationOutcome Outcome,
    StationKey CurrentStation,
    Guid WorkflowVersionId,
    int WorkflowVersion,
    string WorkflowName,
    int ProgressPercent,
    bool IsTerminal,
    bool ManualReviewRequired,
    EvidenceType? ExpectedCapture,
    bool ProcessingPending,
    DateTimeOffset? StationDeadline,
    string? StatusMessage,
    string? DocumentType,
    IReadOnlyList<StationStateDto> Stations,
    DateTimeOffset CreatedAt,
    DateTimeOffset ServerTime,
    bool IsDemo,
    ReviewStatus ReviewStatus,
    bool UsesRequirements = false,
    bool FaceMatchActive = false,
    // Document capture ran out of time: only asking a person is accepted.
    bool CaptureTimedOut = false);

public sealed record CreateSessionResponse(SessionStateDto Session, string AccessToken);

public sealed record SessionEventDto(long Id, KycEventType EventType, StationKey? Station, string? Message, JsonElement? Data, DateTimeOffset OccurredAt);

/// <summary>Flat field list kept for Phase 1 clients. Primary identifiers are always masked.</summary>
public sealed record ResultFieldDto(string Field, string Value, double? Confidence, string Side);

public sealed record CheckResultDto(
    CheckType CheckType, StationKey Station, CheckStatus Status, decimal? Score, decimal? Threshold,
    string? Summary, bool IsMock, int Attempt, DateTimeOffset CreatedAt,
    // Phase 4 (face match only): outcome code, reason codes and recapture target. Never a score, crop or embedding.
    string? OutcomeCode = null, IReadOnlyList<string>? ReasonCodes = null, string? RecaptureTarget = null, string? ContractVersion = null);

public sealed record KycResultDto(
    Guid SessionId,
    string Reference,
    SessionStatus Status,
    VerificationOutcome Outcome,
    bool IsDemo,
    bool AllResultsSimulated,
    string Disclaimer,
    int WorkflowVersion,
    string? DocumentType,
    IReadOnlyList<ResultFieldDto> ExtractedFields,
    CheckResultDto? FaceMatch,
    CheckResultDto? Liveness,
    IReadOnlyList<CheckResultDto> Checks,
    IReadOnlyList<string> Warnings,
    bool ManualReviewRequired,
    DateTimeOffset? CompletedAt,
    ReviewStatus ReviewStatus,
    // Phase 2 OCR result (primary identifier masked); null when OCR did not run.
    OcrResultDto? Ocr = null,
    // A second person approved over checks that did not pass. They stay not passed.
    bool ApprovedByException = false);

public sealed record EvidenceDto(Guid Id, EvidenceType EvidenceType, string ContentType, long SizeBytes, int Attempt, bool IsCurrent, DateTimeOffset CapturedAt,
    DateTimeOffset? DeletedAt, string? DeletedBy, string? DeletionReason,
    // Identified routes only: CURRENT_ROUTE, REPLACED_PAGE, SUPERSEDED_ROUTE or INTAKE_ONLY. Null otherwise.
    string? RouteStatus = null);

/// <summary>Automatic capture: codes only, no text or image data.</summary>
public sealed record CaptureCheckDto(bool Ready, IReadOnlyList<string> Issues, string? DetectedType);
