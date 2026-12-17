using System.ComponentModel.DataAnnotations;
using Kyc.API.Models;

namespace Kyc.API.DTOs;

// auth

public sealed record LoginRequest(
    [Required, StringLength(64, MinimumLength = 3)] string UserName,
    [Required, StringLength(128, MinimumLength = 8)] string Password);

public sealed record UserDto(Guid Id, string UserName, string DisplayName, IReadOnlyList<string> Roles);

public sealed record LoginResponse(string AccessToken, DateTimeOffset ExpiresAt, UserDto User);

// workflow

public sealed record StationConfigurationDto(
    Guid StationId,
    StationKey Key,
    int Sequence,
    string Title,
    string Instructions,
    bool IsEnabled,
    CaptureType CaptureType,
    bool RequireBackSide,
    bool OcrEnabled,
    bool FraudCheckEnabled,
    bool FaceMatchEnabled,
    bool LivenessEnabled,
    decimal MinConfidence,
    decimal LivenessThreshold,
    int MaxRetries,
    int TimeoutSeconds,
    FailureAction FailureAction,
    bool AlwaysRequireManualReview,
    DateTimeOffset UpdatedAt);

public sealed record WorkflowVersionSummaryDto(
    Guid Id, string WorkflowCode, string WorkflowName, int VersionNumber, WorkflowVersionStatus Status, string? Notes,
    DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt, int SessionCount);

public sealed record WorkflowVersionDto(
    Guid Id, Guid WorkflowDefinitionId, string WorkflowCode, string WorkflowName, int VersionNumber, WorkflowVersionStatus Status,
    string? Notes, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt, Guid? BasedOnVersionId, bool IsEditable,
    IReadOnlyList<StationConfigurationDto> Stations,
    bool UsesRequirements, bool IsDefault, IReadOnlyList<RequirementSnapshot> Requirements,
    string? RoutingMode = null, string? CompatibilityContract = null);

/// <summary>Editable station parameters. The station key and sequence are fixed and are not part of this request.</summary>
public sealed record UpdateStationRequest(
    [Required, StringLength(80, MinimumLength = 3)] string Title,
    [Required, StringLength(500, MinimumLength = 1)] string Instructions,
    bool IsEnabled,
    CaptureType CaptureType,
    bool RequireBackSide,
    bool OcrEnabled,
    bool FraudCheckEnabled,
    bool FaceMatchEnabled,
    bool LivenessEnabled,
    [Range(0.5, 0.99)] decimal MinConfidence,
    [Range(0.5, 0.99)] decimal LivenessThreshold,
    [Range(0, 5)] int MaxRetries,
    [Range(30, 3600)] int TimeoutSeconds,
    FailureAction FailureAction,
    bool AlwaysRequireManualReview);

public sealed record CreateDraftRequest([MaxLength(512)] string? Notes, Guid? WorkflowDefinitionId = null);

// Phase 5: workflow definitions and document requirements
public sealed record CreateWorkflowRequest(
    [Required, RegularExpression("^[A-Za-z][A-Za-z0-9_]{2,63}$")] string Code,
    [Required, StringLength(128, MinimumLength = 3)] string Name,
    [StringLength(512)] string? Description);

public sealed record UpdateWorkflowMetadataRequest([Required, StringLength(128, MinimumLength = 3)] string Name, [StringLength(512)] string? Description);

public sealed record CloneWorkflowRequest(string? NewCode, [StringLength(128)] string? NewName, [StringLength(512)] string? Notes);

public sealed record WorkflowDefinitionDto(Guid Id, string Code, string Name, string? Description, bool IsDefault,
    int? PublishedVersion, int? DraftVersion, int VersionCount);

public sealed record RequirementSideInput(string SideKey, string Label, string? Instruction, int Sequence, bool IsRequired = true);

public sealed record RequirementInput(
    string Key, string Name, RequiredDocumentType DocumentType, bool IsRequired, int DisplayOrder, string? Instructions,
    string? AlternativeGroup, decimal? MinOcrConfidence, decimal? MinImageQuality, bool RecaptureAllowed, int MaxAttempts,
    string? OcrProfile, IReadOnlyList<string>? RequiredFields, string? ValidationPolicy, IReadOnlyList<RequirementSideInput> Sides);

public sealed record SetRequirementsRequest(IReadOnlyList<RequirementInput> Requirements);

/// <summary>Routing metadata of a draft: <c>IDENTIFY_AND_ROUTE</c> with the <c>one-identity-document/2</c> contract, or none.</summary>
public sealed record SetRoutingRequest(string? RoutingMode, string? CompatibilityContract);

public sealed record WorkflowValidationReportDto(bool IsValid, IReadOnlyList<Kyc.API.Validators.ValidationIssue> Errors,
    IReadOnlyList<Kyc.API.Validators.ValidationIssue> Warnings);

public sealed record PublishRequest([MaxLength(512)] string? Notes);

/// <summary>Public, applicant-facing view of the active workflow (no thresholds).</summary>
public sealed record PublicStationDto(StationKey Key, int Sequence, string Title, string Instructions, bool IsEnabled, CaptureType CaptureType);
public sealed record ActiveWorkflowDto(Guid VersionId, int VersionNumber, string WorkflowName, IReadOnlyList<PublicStationDto> Stations);

// admin

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public sealed record AdminSessionSummaryDto(
    Guid Id, string Reference, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, StationKey CurrentStation, SessionStatus Status,
    VerificationOutcome Outcome, int ProgressPercent, bool ManualReviewRequired, int WorkflowVersion, string? DocumentType,
    ReviewStatus ReviewStatus, string? PurgeStatus = null);

public sealed record AdminSessionDetailDto(
    SessionStateDto State,
    KycResultDto Result,
    IReadOnlyList<SessionEventDto> Events,
    IReadOnlyList<EvidenceDto> Evidence,
    IReadOnlyList<CheckResultDto> AllChecks,
    IReadOnlyList<ReviewRecordDto> ReviewHistory,
    IReadOnlyList<AuditLogDto> EvidenceAccessLog,
    EvidenceRetentionDto Retention,
    CasePurgeDto? Purge = null,
    BiometricReviewDto? Biometrics = null,
    RawImageStatusDto? RawImages = null,
    ExpiredPurgeDto? ExpiredPurge = null);

/// <summary>Deletion of an expired session's images: when it falls due, what happened, and any hold. Counts and codes only.</summary>
public sealed record ExpiredPurgeDto(string Status, DateTimeOffset ExpiredAt, DateTimeOffset ScheduledFor, int Attempts,
    DateTimeOffset? LastAttemptAt, DateTimeOffset? NextAttemptAt, DateTimeOffset? CompletedAt, int ImagesDeleted, int FilesMissing,
    string? LastFailure, string? HoldReason, string? HeldBy, DateTimeOffset? HeldAt);

public sealed record RetentionExceptionDto(Guid SessionId, string Reference, ExpiredPurgeDto Purge);

public sealed record RetentionHoldRequest([Required, StringLength(256, MinimumLength = 5)] string Reason);

/// <summary>The configured review-age thresholds (null: not set by the owner) and how many pending cases are past each.</summary>
public sealed record ReviewAgeingDto(double? WarningHours, double? EscalationHours, int Waiting, int Warning, int Escalated,
    DateTimeOffset? OldestWaitingSince);

/// <summary>
/// Authoritative raw-image status (see RawImageLifecycle): <c>Warning</c> is the only thing the UI may show as a retention problem.
/// </summary>
public sealed record RawImageStatusDto(string State, bool Warning, int LiveImages);

/// <summary>Achieved PAD score (null: not available) and the minimum acceptable one. Nothing else about PAD is shown.</summary>
public sealed record PadScoreDto(double? AchievedScore, double MinimumScore);

/// <summary>One document's comparison with the selfie. Deliberately carries no score or threshold.</summary>
public sealed record DocumentFaceDto(string DocumentKey, string DocumentType, string? PortraitStatus, string Outcome, string ReasonCode,
    bool Current = true);
// The portrait status is what was found on the document; it is shown apart from the comparison and says nothing about authenticity.

/// <summary>One liveness attempt: its number, where it got to, and its PAD score. No verdict: the reviewer is shown none.</summary>
public sealed record BiometricAttemptDto(int Number, string State, PadScoreDto? Pad);

/// <summary>
/// <see cref="Pad"/> is the current attempt's, or null: an earlier attempt's score is never offered in its place. Earlier
/// attempts are listed apart, as history.
/// </summary>
public sealed record BiometricReviewDto(PadScoreDto? Pad, IReadOnlyList<DocumentFaceDto> FaceComparisons,
    BiometricAttemptDto? CurrentAttempt, IReadOnlyList<BiometricAttemptDto> EarlierAttempts);

/// <summary>Where the destruction of a finally decided case's raw material stands. Counts and codes only.</summary>
public sealed record CasePurgeDto(string Status, string Trigger, DateTimeOffset RequiredAt, int Attempts, DateTimeOffset? LastAttemptAt,
    DateTimeOffset? NextAttemptAt, string? LastFailure, DateTimeOffset? CompletedAt, int ImagesDeleted, int ValuesDeleted);

/// <summary>When this session's images will be purged, or why they are on hold.</summary>
public sealed record EvidenceRetentionDto(bool OnHold, string? HoldReason, DateTimeOffset? PurgeAfter, int RetentionDays, bool CanDelete);

public sealed record AuditLogDto(long Id, string UserName, string Action, string EntityType, string? EntityId,
    string? PreviousValue, string? NewValue, DateTimeOffset Timestamp, string? IpAddress);

public sealed record CountByKey(string Key, int Count);

public sealed record DashboardDto(
    int TotalSessions, int SessionsToday, int InProgress, int Completed, int ManualReview, int Failed, int Cancelled,
    double CompletionRate, IReadOnlyList<CountByKey> ByStatus, IReadOnlyList<CountByKey> ByCurrentStation,
    IReadOnlyList<CountByKey> ByWorkflowVersion, int ActiveWorkflowVersion, bool HasDraft,
    IReadOnlyList<AdminSessionSummaryDto> RecentSessions, string ProcessingServiceStatus,
    int Expired, int PendingReview, int InfoRequested, int EvidenceRetentionDays, int SessionIdleTimeoutMinutes,
    int PurgePending = 0, int PurgeFailed = 0, IReadOnlyList<AdminSessionSummaryDto>? PurgeFailures = null);

// manual review

public sealed record ReviewRecordDto(
    Guid Id, int Round, ReviewAction Action, RecaptureTarget? RecaptureTarget, string Comment, string? ApplicantMessage,
    string ReviewerName, SessionStatus StatusBefore, SessionStatus StatusAfter,
    VerificationOutcome OutcomeBefore, VerificationOutcome OutcomeAfter, DateTimeOffset CreatedAt);

public sealed record ReviewQueueItemDto(
    Guid SessionId, string Reference, ReviewStatus ReviewStatus, SessionStatus Status, VerificationOutcome Outcome,
    int WorkflowVersion, string? DocumentType, IReadOnlyList<string> Reasons, int Round,
    DateTimeOffset CreatedAt, DateTimeOffset WaitingSince, long WaitingMinutes = 0,
    // NOT_CONFIGURED (no threshold set), ON_TIME, WARNING or ESCALATED. Display only: nothing happens to a case because of its age.
    string AgeState = "NOT_CONFIGURED",
    // An exceptional approval has been requested and waits for a second person.
    bool AwaitingSecondApproval = false);

public sealed record ReviewActionRequest(
    ReviewAction Action,
    [Required, StringLength(2000, MinimumLength = 3)] string Comment,
    RecaptureTarget? RecaptureTarget,
    [StringLength(256)] string? ApplicantMessage,
    // Rule R1, APPROVE only: the driving licence's "valid till" date as read by the reviewer from the image, required
    // when OCR could not establish it. A past date blocks approval; an established EXPIRED status cannot be overridden.
    DateOnly? DocumentExpiryDate = null,
    // Required to reject and to request an exceptional approval.
    Kyc.API.Contracts.V1.ReasonCategory? ReasonCategory = null,
    // Ids of this case's captured images that were examined; required for any approval.
    IReadOnlyList<Guid>? EvidenceRefs = null,
    // COMMENT only: the decision event this note corrects. The earlier event is never changed.
    Guid? CorrectsEventId = null,
    // REQUEST_EXCEPTION only: the ids of every blocker the exception is asked for. Nothing is excepted unless named.
    IReadOnlyList<string>? ExceptedBlockers = null);

public sealed record ReviewBlockerDto(string Code, Kyc.API.Contracts.V1.CheckOutcome Outcome, string Explanation,
    // Identifies this one blocker; Detail names the document field or rule behind it.
    string Id, string? Detail = null,
    // Whether an exception may be asked for this one (AD-11). False unless the server says otherwise.
    bool ExceptionPermitted = false);

/// <summary>The latest exception of a case and exactly what it was asked for. It changes no check result.</summary>
public sealed record ExceptionRecordDto(string State, IReadOnlyList<ReviewBlockerDto> Blockers);

public sealed record PendingExceptionDto(string RequestedBy, bool RequestedByYou, Kyc.API.Contracts.V1.ReasonCategory? ReasonCategory,
    string Explanation, IReadOnlyList<string> EvidenceRefs, DateTimeOffset RequestedAt, Guid ExceptionId);

/// <summary>
/// What the caller may do with a case and what stands against approving it. <c>Blockers</c> is filled only while the case
/// awaits a decision; <c>Glossary</c> explains every blocker code, including ones recorded in older timeline entries.
/// </summary>
public sealed record ReviewContextDto(
    Kyc.API.Contracts.V1.CaseState CaseState, bool CanDecide, bool ExceptionRequired, IReadOnlyList<ReviewBlockerDto> Blockers,
    PendingExceptionDto? PendingException, IReadOnlyDictionary<string, string> Glossary,
    IReadOnlyList<Kyc.API.Contracts.V1.DecisionEvent> Events, string? ApprovalUnavailable = null,
    // Whether the caller may approve or refuse the pending request, why not, and whether any account could.
    bool CanSecondApprove = false, string? SecondApprovalBlockedReason = null, bool EligibleApproverExists = true,
    // Ids of the blockers that take no exception: while any stands, no exception can be asked for or approved.
    IReadOnlyList<string>? NoException = null, ExceptionRecordDto? Exception = null);

// assessments

/// <summary>One recorded assessment. <c>Problem</c> is why it does not satisfy its check (null when it does).</summary>
/// <summary><see cref="Historical"/>: about an attempt, image or reading the case has moved on from.</summary>
public sealed record AssessmentItemDto(Kyc.API.Contracts.V1.AssessmentResult Assessment, string Label, string? Problem, bool Historical = false);

/// <summary>A check the case must have for which nothing is recorded.</summary>
public sealed record MissingAssessmentDto(Kyc.API.Contracts.V1.AssessmentType AssessmentType, string Label, string? RequirementKey,
    Kyc.API.Contracts.V1.PageKey? PageKey);

/// <summary>A compared value as the reading of one document holds it (masked rules apply; null once deleted).</summary>
public sealed record SourceValueDto(string FieldKey, string Label, string RequirementKey, string DocumentType, string? Side, string? Value,
    string? Status);

public sealed record CaseAssessmentsDto(bool AllMandatorySatisfied, IReadOnlyList<AssessmentItemDto> Items,
    IReadOnlyList<MissingAssessmentDto> Missing, IReadOnlyList<SourceValueDto> SourceValues);

// evidence lifecycle

public sealed record DeleteEvidenceRequest(
    [Required, StringLength(256, MinimumLength = 5)] string Reason,
    Guid? EvidenceId);

public sealed record DeleteEvidenceResponse(int Deleted, IReadOnlyList<Guid> EvidenceIds);
