using System.Text.Json.Serialization;

namespace Kyc.API.Models;

/// <summary>The six fixed primary stations. Numeric values are the fixed sequence and must never change.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StationKey>))]
public enum StationKey
{
    SESSION_INITIALIZATION = 1,
    DOCUMENT_CAPTURE = 2,
    DOCUMENT_VERIFICATION = 3,
    SELFIE_CAPTURE = 4,
    BIOMETRIC_VERIFICATION = 5,
    VERIFICATION_RESULT = 6,
}

[JsonConverter(typeof(JsonStringEnumConverter<StationStatus>))]
public enum StationStatus { PENDING, ACTIVE, COMPLETED, FAILED, MANUAL_REVIEW, SKIPPED }

[JsonConverter(typeof(JsonStringEnumConverter<SessionStatus>))]
public enum SessionStatus { CREATED, IN_PROGRESS, MANUAL_REVIEW, COMPLETED, FAILED, CANCELLED, EXPIRED }

/// <summary>Overall outcome. Phase 1 never produces "verified": every outcome is a DEMO outcome.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VerificationOutcome>))]
public enum VerificationOutcome { PENDING, DEMO_PASSED, DEMO_FAILED, MANUAL_REVIEW, CANCELLED, EXPIRED, REVIEW_APPROVED, REVIEW_REJECTED }

[JsonConverter(typeof(JsonStringEnumConverter<KycEventType>))]
public enum KycEventType
{
    SESSION_CREATED,
    SESSION_STARTED,
    CAMERA_INITIALIZED,
    DOCUMENT_CAPTURE_STARTED,
    DOCUMENT_CAPTURED,
    OCR_STARTED,
    OCR_COMPLETED,
    DOCUMENT_VALIDATED,
    SELFIE_CAPTURE_STARTED,
    SELFIE_CAPTURED,
    FACE_MATCH_STARTED,
    FACE_MATCH_COMPLETED,
    LIVENESS_STARTED,
    LIVENESS_COMPLETED,
    LIVENESS_CHALLENGE_ISSUED,
    LIVENESS_REJECTED,
    LIVENESS_OUTCOME,
    FACE_MATCH_EVIDENCE_READ,
    FACE_MATCH_OUTCOME,
    KYC_COMPLETED,
    KYC_FAILED,
    MANUAL_REVIEW_REQUIRED,
    // Additional lifecycle events
    STATION_ACTIVATED,
    STATION_COMPLETED,
    STATION_SKIPPED,
    STATION_FAILED,
    STATION_TIMEOUT,
    RETRY_REQUIRED,
    PROCESSING_ERROR,
    SESSION_CANCELLED,
    // Phase 1.1: expiry, manual review and evidence lifecycle
    SESSION_EXPIRED,
    REVIEW_COMMENTED,
    REVIEW_APPROVED,
    REVIEW_REJECTED,
    REVIEW_INFO_REQUESTED,
    SESSION_REOPENED,
    EVIDENCE_DELETED,
    // Phase 5 stage 4: requirement-driven capture (no identifiers, text or paths are ever recorded in these events)
    REQUIREMENT_PROGRESS_INITIALIZED,
    REQUIREMENT_SIDE_CAPTURED,
    REQUIREMENT_CAPTURE_REJECTED,
    REQUIREMENT_RECAPTURE_REQUESTED,
    REQUIREMENT_ATTEMPTS_EXHAUSTED,
    REQUIREMENT_ALTERNATIVE_SATISFIED,
    REQUIREMENT_COMPLETED,
    // Phase 5 stage 4.1: optional requirements
    REQUIREMENT_SKIPPED,
    REQUIREMENT_SKIP_REJECTED,
    REQUIREMENT_PROCESSED,
    // R1: driving licence expiry
    DOCUMENT_EXPIRY_CHECKED,
    // Applicant fallbacks when automation does not succeed
    CAPTURE_MANUAL_FALLBACK,
    ASSISTED_REVIEW_REQUESTED,
    DOCUMENT_UNVERIFIED,
    DOCUMENT_BACK_NOT_REQUIRED,
}

/// <summary>What a capture station asks the camera for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CaptureType>))]
public enum CaptureType { NONE, DOCUMENT, SELFIE }

[JsonConverter(typeof(JsonStringEnumConverter<EvidenceType>))]
/// <summary>DOCUMENT_INTAKE is neutral evidence for a page whose type and role are not yet established; it satisfies no route page
/// until a completed identification promotes it to the route's primary page. Stored as text, so adding it needs no schema change.</summary>
public enum EvidenceType { DOCUMENT_FRONT, DOCUMENT_BACK, SELFIE, DOCUMENT_INTAKE }

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowVersionStatus>))]
public enum WorkflowVersionStatus { DRAFT, PUBLISHED, RETIRED }

/// <summary>
/// What a workflow configures for a station that exhausts its retries. Since D3/D4 both values end the same way, with a person:
/// FAIL_SESSION is kept only because published versions and session snapshots store it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<FailureAction>))]
public enum FailureAction { FAIL_SESSION, MANUAL_REVIEW }

[JsonConverter(typeof(JsonStringEnumConverter<CheckType>))]
public enum CheckType
{
    DOCUMENT_DETECTION,
    DOCUMENT_CLASSIFICATION,
    OCR,
    MRZ,
    QR_BARCODE,
    FRAUD_DETECTION,
    FACE_DETECTION,
    FACE_MATCH,
    LIVENESS,
    OVERALL,
}

[JsonConverter(typeof(JsonStringEnumConverter<CheckStatus>))]
public enum CheckStatus { PASSED, FAILED, WARNING, SKIPPED, INCONCLUSIVE, SIMULATED }

/// <summary>State of the human review of a session (independent of the automated demo outcome).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReviewStatus>))]
public enum ReviewStatus { NOT_REQUIRED, PENDING, INFO_REQUESTED, APPROVED, REJECTED }

[JsonConverter(typeof(JsonStringEnumConverter<ReviewAction>))]
public enum ReviewAction
{
    COMMENT, APPROVE, REJECT, REQUEST_INFO,
    // Decision D4: an operator only recommends; a departure from failed or unavailable checks needs two people.
    RECOMMEND_APPROVAL, RECOMMEND_REJECTION, REQUEST_EXCEPTION, APPROVE_EXCEPTION, REFUSE_EXCEPTION,
    // The requester withdraws their own exception request.
    CANCEL_EXCEPTION,
}

/// <summary>What the applicant must re-capture when a reviewer requests more information.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecaptureTarget>))]
public enum RecaptureTarget { DOCUMENT, SELFIE }

public static class Roles
{
    public const string Administrator = "Administrator";
    public const string KycOperator = "KycOperator";
    public const string AdminOrOperator = Administrator + "," + KycOperator;
    /// <summary>
    /// Authority to approve or refuse another person's exceptional approval request, and nothing else. No other role implies
    /// it. It is granted only by the host command (StaffCommand), never through the web application.
    /// </summary>
    public const string IndependentApprover = "IndependentApprover";
    public const string AnyStaff = AdminOrOperator + "," + IndependentApprover;
}

/// <summary>Document types an administrator may require. ANY_SUPPORTED exists only for the legacy-compatible default workflow.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RequiredDocumentType>))]
public enum RequiredDocumentType { AADHAAR, PAN, PASSPORT, DRIVING_LICENSE, VOTER_ID, ANY_SUPPORTED }

/// <summary>State of one side/page of one requirement within one session.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RequirementSideStatus>))]
public enum RequirementSideStatus { PENDING, CAPTURED, VERIFIED, NEEDS_RECAPTURE, MANUAL_REVIEW, FAILED, SKIPPED }

public enum CasePurgeStatus { PENDING, INCOMPLETE, COMPLETED }

/// <summary>
/// Which outcomes end a case for good and therefore require its raw material to be destroyed: a reviewer's approval or rejection,
/// and an automated approval (only possible through the approval gate, which is re-checked before anything is deleted). A case
/// awaiting review or recapture, a cancelled or expired session, a timeout, a failure and any intermediate station result are not
/// final decisions. DEMO_FAILED is no longer produced and, not being an authorized decision, destroys nothing.
/// </summary>
public static class FinalDecision
{
    public static bool IsFinal(VerificationOutcome outcome) => outcome is VerificationOutcome.REVIEW_APPROVED
        or VerificationOutcome.REVIEW_REJECTED or VerificationOutcome.DEMO_PASSED;
}
