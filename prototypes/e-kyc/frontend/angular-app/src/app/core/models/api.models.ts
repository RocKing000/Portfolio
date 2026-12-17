import type { AssessmentResult, AssessmentType, CaseState, CheckOutcome, PageKey, ReasonCategory } from './programme-contracts';
/** TypeScript mirror of the ASP.NET Core API contracts (backend/Kyc.API/DTOs). */

export type StationKey =
  | 'SESSION_INITIALIZATION'
  | 'DOCUMENT_CAPTURE'
  | 'DOCUMENT_VERIFICATION'
  | 'SELFIE_CAPTURE'
  | 'BIOMETRIC_VERIFICATION'
  | 'VERIFICATION_RESULT';

export const STATION_ORDER: readonly StationKey[] = [
  'SESSION_INITIALIZATION',
  'DOCUMENT_CAPTURE',
  'DOCUMENT_VERIFICATION',
  'SELFIE_CAPTURE',
  'BIOMETRIC_VERIFICATION',
  'VERIFICATION_RESULT',
];

export type StationStatus = 'PENDING' | 'ACTIVE' | 'COMPLETED' | 'FAILED' | 'MANUAL_REVIEW' | 'SKIPPED';
export type SessionStatus = 'CREATED' | 'IN_PROGRESS' | 'MANUAL_REVIEW' | 'COMPLETED' | 'FAILED' | 'CANCELLED' | 'EXPIRED';
export type VerificationOutcome =
  | 'PENDING'
  | 'DEMO_PASSED'
  | 'DEMO_FAILED'
  | 'MANUAL_REVIEW'
  | 'CANCELLED'
  | 'EXPIRED'
  | 'REVIEW_APPROVED'
  | 'REVIEW_REJECTED';
export type ReviewStatus = 'NOT_REQUIRED' | 'PENDING' | 'INFO_REQUESTED' | 'APPROVED' | 'REJECTED';
export type ReviewAction =
  | 'COMMENT' | 'APPROVE' | 'REJECT' | 'REQUEST_INFO'
  | 'RECOMMEND_APPROVAL' | 'RECOMMEND_REJECTION' | 'REQUEST_EXCEPTION' | 'APPROVE_EXCEPTION' | 'REFUSE_EXCEPTION' | 'CANCEL_EXCEPTION';
export type RecaptureTarget = 'DOCUMENT' | 'SELFIE';
export type CaptureType = 'NONE' | 'DOCUMENT' | 'SELFIE';
export type EvidenceType = 'DOCUMENT_FRONT' | 'DOCUMENT_BACK' | 'SELFIE';
export type WorkflowVersionStatus = 'DRAFT' | 'PUBLISHED' | 'RETIRED';
export type FailureAction = 'FAIL_SESSION' | 'MANUAL_REVIEW';
export type CheckStatus = 'PASSED' | 'FAILED' | 'WARNING' | 'SKIPPED' | 'INCONCLUSIVE' | 'SIMULATED';
export type CheckType =
  | 'DOCUMENT_DETECTION'
  | 'DOCUMENT_CLASSIFICATION'
  | 'OCR'
  | 'MRZ'
  | 'QR_BARCODE'
  | 'FRAUD_DETECTION'
  | 'FACE_DETECTION'
  | 'FACE_MATCH'
  | 'LIVENESS'
  | 'OVERALL';

export type KycEventType =
  | 'SESSION_CREATED' | 'SESSION_STARTED' | 'CAMERA_INITIALIZED' | 'DOCUMENT_CAPTURE_STARTED' | 'DOCUMENT_CAPTURED'
  | 'OCR_STARTED' | 'OCR_COMPLETED' | 'DOCUMENT_VALIDATED' | 'SELFIE_CAPTURE_STARTED' | 'SELFIE_CAPTURED'
  | 'FACE_MATCH_STARTED' | 'FACE_MATCH_COMPLETED' | 'LIVENESS_STARTED' | 'LIVENESS_COMPLETED' | 'LIVENESS_CHALLENGE_ISSUED' | 'LIVENESS_REJECTED' | 'LIVENESS_OUTCOME' | 'KYC_COMPLETED'
  | 'KYC_FAILED' | 'MANUAL_REVIEW_REQUIRED' | 'STATION_ACTIVATED' | 'STATION_COMPLETED' | 'STATION_SKIPPED'
  | 'STATION_FAILED' | 'STATION_TIMEOUT' | 'RETRY_REQUIRED' | 'PROCESSING_ERROR' | 'SESSION_CANCELLED'
  | 'SESSION_EXPIRED' | 'REVIEW_COMMENTED' | 'REVIEW_APPROVED' | 'REVIEW_REJECTED' | 'REVIEW_INFO_REQUESTED'
  | 'SESSION_REOPENED' | 'EVIDENCE_DELETED';

export interface StationState {
  key: StationKey;
  sequence: number;
  title: string;
  instructions: string;
  isEnabled: boolean;
  status: StationStatus;
  captureType: CaptureType;
  requireBackSide: boolean;
  ocrEnabled: boolean;
  faceMatchEnabled: boolean;
  livenessEnabled: boolean;
  retriesUsed: number;
  maxRetries: number;
  timeoutSeconds: number;
  startedAt: string | null;
  completedAt: string | null;
  message: string | null;
}

// Phase 3 liveness (the backend decides; these are display shapes only)
export type LivenessOutcome = 'LIVE_CONFIRMED' | 'RETRY_REQUIRED' | 'INCONCLUSIVE' | 'SPOOF_SUSPECTED';
export interface LivenessStatus {
  enabled: boolean; state: string; outcome: LivenessOutcome | null; reasonCodes: string[]; message: string | null;
  challengeCompleted: boolean; identityMatched: boolean; attemptsUsed: number; maxAttempts: number; canRetry: boolean; contractVersion: string;
}
/** Automated check: only the current instruction and the server's decision, never measurements or the remaining order. */
export interface LivenessStream {
  challengeId: string; attemptNumber: number; maxAttempts: number;
  state: string; instruction: string; hint: string | null; action: string | null;
  completedActions: number; totalActions: number; captured: boolean; canRetry: boolean;
  padStatus: string | null; outcome: LivenessOutcome | null; message: string | null;
  nextSequence: number; expiresAt: string; contractVersion: string;
  /** A new sentence for this attempt. Null once the attempt is decided. */
  readAloud?: string | null;
}
/** `session` is present only when the selfie was captured or the attempt was closed. */
export interface LivenessStreamResult { liveness: LivenessStream; session: SessionState | null; }

export interface SessionState {
  id: string;
  reference: string;
  status: SessionStatus;
  outcome: VerificationOutcome;
  currentStation: StationKey;
  workflowVersionId: string;
  workflowVersion: number;
  workflowName: string;
  progressPercent: number;
  isTerminal: boolean;
  manualReviewRequired: boolean;
  expectedCapture: EvidenceType | null;
  processingPending: boolean;
  stationDeadline: string | null;
  statusMessage: string | null;
  documentType: string | null;
  stations: StationState[];
  createdAt: string;
  serverTime: string;
  isDemo: boolean;
  reviewStatus: ReviewStatus;
  /** True when the session's own snapshot carries document requirements (server decides; never a client flag). */
  usesRequirements?: boolean;
  /** The server compares each document portrait with the selfie, whatever the workflow's legacy flag says. */
  faceMatchActive?: boolean;
  /** Document capture ran out of time: only asking a person is accepted. */
  captureTimedOut?: boolean;
}

export interface CreateSessionResponse {
  session: SessionState;
  accessToken: string;
}

export interface StartSessionRequest {
  cameraLabel?: string | null;
  cameraCount?: number | null;
  facingMode?: string | null;
  width?: number | null;
  height?: number | null;
}

export interface SessionEvent {
  id: number;
  eventType: KycEventType;
  station: StationKey | null;
  message: string | null;
  data: Record<string, unknown> | null;
  occurredAt: string;
}

export interface ResultField {
  field: string;
  value: string;
  confidence: number | null;
  side: string;
}

export interface CheckResult {
  checkType: CheckType;
  station: StationKey;
  status: CheckStatus;
  score: number | null;
  threshold: number | null;
  summary: string | null;
  isMock: boolean;
  attempt: number;
  createdAt: string;
  /** Phase 4 face match only: the backend's outcome code, reason codes and which image to retake. Never a score. */
  outcomeCode?: FaceMatchOutcome | null;
  reasonCodes?: string[] | null;
  contractVersion?: string | null;
}

export type FaceMatchOutcome = 'MATCH' | 'NO_MATCH' | 'INCONCLUSIVE' | 'PORTRAIT_NOT_FOUND' | 'FACE_NOT_FOUND' | 'MULTIPLE_FACES' | 'PROCESSING_ERROR' | 'UNAVAILABLE';

export interface KycResult {
  /** A second person approved over checks that did not pass. */
  approvedByException?: boolean;
  sessionId: string;
  reference: string;
  status: SessionStatus;
  outcome: VerificationOutcome;
  isDemo: boolean;
  allResultsSimulated: boolean;
  disclaimer: string;
  workflowVersion: number;
  documentType: string | null;
  extractedFields: ResultField[];
  faceMatch: CheckResult | null;
  liveness: CheckResult | null;
  checks: CheckResult[];
  warnings: string[];
  manualReviewRequired: boolean;
  completedAt: string | null;
  reviewStatus: ReviewStatus;
  /** Phase 2 OCR result; null when OCR did not run (e.g. legacy sessions or OCR disabled). */
  ocr?: OcrResult | null;
}

// OCR (Phase 2)

export type OcrAction = 'PROCEED' | 'MANUAL_REVIEW' | 'RETRY' | 'REJECT';
/** Driving licence expiry (rule R1). EXPIRED is final; UNRESOLVED cannot be approved (nobody types dates in). */
export type ExpiryStatus = 'VALID' | 'EXPIRED' | 'UNRESOLVED';
export type ConfidenceBand = 'HIGH' | 'MEDIUM' | 'LOW';

/**
 * One extracted field. For the primary identification number `value` is always null and `maskedValue` holds the
 * masked form (e.g. XXXX XXXX 1234): the API never sends the full number in routine responses.
 */
export interface OcrField {
  name: string;
  label: string;
  value: string | null;
  maskedValue: string | null;
  isPrimaryIdentifier: boolean;
  sensitivity: string;
  ocrConfidence: number;
  extractionConfidence: number;
  band: ConfidenceBand | string;
  validationStatus: string;
  validationCode: string | null;
  required: boolean;
  side: string | null;
  canonicalKey?: string | null;
  /** Reading status set by OCR; descriptive, never a verification outcome. */
  status?: 'USABLE' | 'UNAVAILABLE' | 'AMBIGUOUS' | null;
  source?: string | null;
  reconciliation?: string | null;
  /** Staff views only; identification numbers masked. */
  candidates?: { source: string; value: string | null; status: string }[] | null;
  notes?: string[] | null;
  /** Whether the workflow requires this detail, and how it fared. Says nothing about genuineness. */
  mandatory?: boolean | null;
  detailOutcome?: DetailOutcome | null;
  detailReason?: string | null;
  detailExplanation?: string | null;
}

export type DetailOutcome = 'VALID' | 'INVALID' | 'MISSING' | 'UNCERTAIN' | 'NOT_APPLICABLE';

/** A rule over several details of one document. */
export interface DetailCheck {
  rule: string;
  fields: string[];
  outcome: DetailOutcome;
  reason: string;
  explanation: string;
}

/** Recognised text of one analysis. Never persist it in the browser. */
export interface OcrText {
  resultId: string;
  documentType: string | null;
  unmasked: boolean;
  unmaskedAvailable: boolean;
  unmaskedPurgedAt: string | null;
  pages: { side: string; lines: { order: number; text: string; score: number; box: number[] }[] }[];
  candidates: { field: string; source: string; value: string | null; status: string }[];
  expiresInSeconds: number | null;
  notice: string;
}

export interface OcrResult {
  /** Present only for the reading the case currently holds, when its workflow has requirements. */
  detailRuleset?: string | null;
  detailChecks?: DetailCheck[] | null;
  id: string;
  attempt: number;
  isCurrent: boolean;
  documentType: string | null;
  classificationConfidence: number;
  recommendedAction: OcrAction;
  /** Always "OCR: text extracted, not verified". */
  verificationLabel: string;
  isMock: boolean;
  engine: string;
  engineVersion: string;
  schemaVersion: string;
  catalogueVersion: string;
  maskingPolicyVersion: string;
  fields: OcrField[];
  warnings: string[];
  reviewReasons: string[];
  retryReasons: string[];
  guidance: string[];
  timings: Record<string, number>;
  /** True only for an Administrator, a non-Aadhaar document and an identifier that is still stored. */
  canUnmask: boolean;
  createdAt: string;
  /** REJECT reasons (DOCUMENT_EXPIRED for an expired driving licence). */
  rejectReasons: string[];
  /** Driving licence only; null for documents without an expiry rule. */
  expiryStatus: ExpiryStatus | null;
  expiryCode: string | null;
  /** "Today" (yyyy-mm-dd) in expiryTimeZone when the expiry was evaluated. */
  expiryEvaluatedOn: string | null;
  expiryTimeZone: string | null;
  requirementKey?: string | null;
  registryVersion?: string | null;
  fieldNotes?: string[] | null;
  /** Staff views only. */
  hasText?: boolean;
  canUnmaskText?: boolean;
}

export interface UnmaskIdentifierRequest {
  fieldName: string;
  reason: string;
}

/** Sent with Cache-Control: no-store. Never persist it; hide it after expiresInSeconds. */
export interface UnmaskIdentifierResponse {
  fieldName: string;
  value: string;
  expiresInSeconds: number;
  notice: string;
}

// workflow

export interface PublicStation {
  key: StationKey;
  sequence: number;
  title: string;
  instructions: string;
  isEnabled: boolean;
  captureType: CaptureType;
}

export interface ActiveWorkflow {
  versionId: string;
  versionNumber: number;
  workflowName: string;
  stations: PublicStation[];
}

export interface StationConfiguration {
  stationId: string;
  key: StationKey;
  sequence: number;
  title: string;
  instructions: string;
  isEnabled: boolean;
  captureType: CaptureType;
  requireBackSide: boolean;
  ocrEnabled: boolean;
  fraudCheckEnabled: boolean;
  faceMatchEnabled: boolean;
  livenessEnabled: boolean;
  minConfidence: number;
  livenessThreshold: number;
  maxRetries: number;
  timeoutSeconds: number;
  failureAction: FailureAction;
  alwaysRequireManualReview: boolean;
  updatedAt: string;
}

export type UpdateStationRequest = Omit<StationConfiguration, 'stationId' | 'key' | 'sequence' | 'updatedAt'>;

export interface WorkflowVersionSummary {
  id: string;
  workflowCode: string;
  workflowName: string;
  versionNumber: number;
  status: WorkflowVersionStatus;
  notes: string | null;
  createdAt: string;
  publishedAt: string | null;
  sessionCount: number;
}

export interface WorkflowVersion {
  id: string;
  workflowDefinitionId: string;
  workflowCode: string;
  workflowName: string;
  versionNumber: number;
  status: WorkflowVersionStatus;
  notes: string | null;
  createdAt: string;
  publishedAt: string | null;
  basedOnVersionId: string | null;
  isEditable: boolean;
  stations: StationConfiguration[];
  /** False = legacy single-document capture (no requirement rows). */
  usesRequirements: boolean;
  /** True when this version's workflow is the one new sessions use. */
  isDefault: boolean;
  requirements: WorkflowRequirement[];
}

// Phase 5: workflow definitions and document requirements (contracts mirror the .NET DTOs)

/** Mirrors the backend `RequiredDocumentType`. ANY_SUPPORTED exists only for the legacy-compatible default. */
export type RequiredDocumentType = 'AADHAAR' | 'PAN' | 'PASSPORT' | 'DRIVING_LICENSE' | 'VOTER_ID' | 'ANY_SUPPORTED';
export type RequirementValidationPolicy = 'STANDARD' | 'ALWAYS_MANUAL_REVIEW';

export interface WorkflowRequirementSide {
  sideKey: string;
  label: string;
  instruction: string | null;
  sequence: number;
  isRequired: boolean;
}

export interface WorkflowRequirement {
  key: string;
  name: string;
  documentType: RequiredDocumentType;
  isRequired: boolean;
  displayOrder: number;
  instructions: string | null;
  alternativeGroup: string | null;
  minOcrConfidence: number | null;
  minImageQuality: number | null;
  recaptureAllowed: boolean;
  maxAttempts: number;
  ocrProfile: string;
  /** Format-checked by the server only; not validated against the OCR catalogue. */
  requiredFields: string[];
  validationPolicy: RequirementValidationPolicy;
  sides: WorkflowRequirementSide[];
}

export interface SetRequirementsRequest {
  requirements: WorkflowRequirement[];
}

export interface WorkflowDefinition {
  id: string;
  code: string;
  name: string;
  description: string | null;
  isDefault: boolean;
  publishedVersion: number | null;
  draftVersion: number | null;
  versionCount: number;
}

export interface CreateWorkflowRequest {
  code: string;
  name: string;
  description: string | null;
}

export interface CloneWorkflowRequest {
  newCode: string | null;
  newName: string | null;
  notes: string | null;
}

export interface ValidationIssue {
  field: string;
  message: string;
}

export interface WorkflowValidationReport {
  isValid: boolean;
  errors: ValidationIssue[];
  warnings: ValidationIssue[];
}

// auth & admin

export interface UserInfo {
  id: string;
  userName: string;
  displayName: string;
  roles: string[];
}

export interface LoginResponse {
  accessToken: string;
  expiresAt: string;
  user: UserInfo;
}

export interface PagedResult<T> {
  items: T[];
  page: number;
  pageSize: number;
  total: number;
}

export interface AdminSessionSummary {
  id: string;
  reference: string;
  createdAt: string;
  updatedAt: string;
  currentStation: StationKey;
  status: SessionStatus;
  outcome: VerificationOutcome;
  progressPercent: number;
  manualReviewRequired: boolean;
  workflowVersion: number;
  documentType: string | null;
  reviewStatus: ReviewStatus;
  /** Final-decision deletion status, when the case has one. */
  purgeStatus?: CasePurge['status'] | null;
}

export interface Evidence {
  id: string;
  evidenceType: EvidenceType;
  contentType: string;
  sizeBytes: number;
  attempt: number;
  isCurrent: boolean;
  capturedAt: string;
  deletedAt: string | null;
  deletedBy: string | null;
  deletionReason: string | null;
}

export interface EvidenceRetention {
  onHold: boolean;
  holdReason: string | null;
  purgeAfter: string | null;
  retentionDays: number;
  canDelete: boolean;
}

/** Automatic capture: the server's answer about one frame. Codes only. */
export interface CaptureCheck {
  ready: boolean;
  issues: string[];
  detectedType: string | null;
}

/** Set only when the applicant pressed the manual shutter. */
export type CaptureMethod = 'MANUAL_FALLBACK' | 'ASSISTED_REVIEW';

export interface CaptureCheckTarget {
  selfie: boolean;
  requirementKey?: string;
  sideKey?: string;
}

export interface ReviewRecord {
  id: string;
  round: number;
  action: ReviewAction;
  recaptureTarget: RecaptureTarget | null;
  comment: string;
  applicantMessage: string | null;
  reviewerName: string;
  statusBefore: SessionStatus;
  statusAfter: SessionStatus;
  outcomeBefore: VerificationOutcome;
  outcomeAfter: VerificationOutcome;
  createdAt: string;
}

export type ReviewAgeState = 'NOT_CONFIGURED' | 'ON_TIME' | 'WARNING' | 'ESCALATED' | 'NOT_WAITING';

/** Configured review-age thresholds (null: not set) and how many pending cases are past each. */
export interface ReviewAgeing {
  warningHours: number | null;
  escalationHours: number | null;
  waiting: number;
  warning: number;
  escalated: number;
  oldestWaitingSince: string | null;
}

/** Deletion of an expired session's images: schedule, outcome and any retention hold. */
export interface ExpiredPurge {
  status: 'SCHEDULED' | 'INCOMPLETE' | 'COMPLETED';
  expiredAt: string;
  scheduledFor: string;
  attempts: number;
  completedAt: string | null;
  imagesDeleted: number;
  filesMissing: number;
  lastFailure: string | null;
  holdReason: string | null;
  heldBy: string | null;
  heldAt: string | null;
}

export interface ReviewQueueItem {
  sessionId: string;
  reference: string;
  reviewStatus: ReviewStatus;
  status: SessionStatus;
  outcome: VerificationOutcome;
  workflowVersion: number;
  documentType: string | null;
  reasons: string[];
  round: number;
  createdAt: string;
  waitingSince: string;
  waitingMinutes?: number;
  ageState?: ReviewAgeState;
  awaitingSecondApproval?: boolean;
}

export interface ReviewActionRequest {
  action: ReviewAction;
  comment: string;
  recaptureTarget?: RecaptureTarget | null;
  applicantMessage?: string | null;
  reasonCategory?: ReasonCategory;
  evidenceRefs?: string[];
  /** REQUEST_EXCEPTION only: every blocker the exception is asked for, by id. */
  exceptedBlockers?: string[];
}

export interface ReviewBlocker {
  code: string;
  outcome: CheckOutcome;
  explanation: string;
  id: string;
  /** The document field or rule behind the blocker. */
  detail?: string | null;
  /** The server's verdict; anything but true takes no exception. */
  exceptionPermitted?: boolean;
}

/** The latest exception of a case and what it covers. It changes no check result. */
export interface ExceptionRecord {
  state: 'REQUESTED' | 'APPROVED' | 'REFUSED' | 'CANCELLED';
  blockers: ReviewBlocker[];
}

export interface PendingException {
  requestedBy: string;
  requestedByYou: boolean;
  reasonCategory: ReasonCategory | null;
  explanation: string;
  evidenceRefs: string[];
  requestedAt: string;
  exceptionId?: string;
}

/** What the signed-in person may do with a case and what stands against approving it (server's verdict). */
export interface ReviewContext {
  caseState: CaseState;
  canDecide: boolean;
  exceptionRequired: boolean;
  blockers: ReviewBlocker[];
  pendingException: PendingException | null;
  exception?: ExceptionRecord | null;
  glossary: Record<string, string>;
  /** Why no approval is possible at all (the original images are gone); rejection stays possible. */
  approvalUnavailable?: string | null;
  /** This person holds independent second-approval authority and is independent of the requester (server's verdict). */
  canSecondApprove?: boolean;
  secondApprovalBlockedReason?: string | null;
  /** False when no account could give the second approval. */
  eligibleApproverExists?: boolean;
  /** Blockers that take no exception: while any stands, the case can only be rejected. */
  noException?: string[] | null;
}

export interface DeleteEvidenceResponse {
  deleted: number;
  evidenceIds: string[];
}

export interface AdminSessionDetail {
  state: SessionState;
  result: KycResult;
  events: SessionEvent[];
  evidence: Evidence[];
  allChecks: CheckResult[];
  reviewHistory: ReviewRecord[];
  evidenceAccessLog: AuditLog[];
  retention: EvidenceRetention;
  /** Present once the case has a final decision that requires its raw material to be destroyed. */
  purge?: CasePurge | null;
  biometrics?: BiometricReview | null;
  rawImages?: RawImageStatus | null;
  expiredPurge?: ExpiredPurge | null;
}

export type RawImageState =
  | 'NONE' | 'IN_USE' | 'RETAINED' | 'PURGE_PENDING' | 'PURGE_OVERDUE' | 'PURGE_FAILED' | 'PURGED'
  | 'RETENTION_OVERDUE' | 'RETENTION_UNRESOLVED' | 'INCONSISTENT';

/** The server's verdict on this case's raw images. Only `warning` marks a retention problem. */
export interface RawImageStatus {
  state: RawImageState;
  warning: boolean;
  liveImages: number;
}

export type ComparisonOutcome = 'PASSED' | 'BELOW_THRESHOLD' | 'INCONCLUSIVE' | 'UNAVAILABLE' | 'NO_PORTRAIT' | 'NOT_APPLICABLE';

/** Staff view of the biometric checks. PAD is a score and a minimum only; face comparisons carry no score. */
export interface BiometricReview {
  pad?: { achievedScore: number | null; minimumScore: number } | null;
  faceComparisons: {
    documentKey: string; documentType: string; portraitStatus: string | null; outcome: ComparisonOutcome; reasonCode: string;
    /** False: made from a selfie or page the case no longer stands on. */
    current?: boolean;
  }[];
  currentAttempt?: BiometricAttempt | null;
  earlierAttempts?: BiometricAttempt[];
}

export interface BiometricAttempt {
  number: number;
  state: 'ISSUED' | 'PROCESSING' | 'FINAL' | 'EXPIRED';
  pad?: { achievedScore: number | null; minimumScore: number } | null;
}

export interface CasePurge {
  status: 'PENDING' | 'INCOMPLETE' | 'COMPLETED';
  trigger: string;
  requiredAt: string;
  attempts: number;
  lastAttemptAt: string | null;
  nextAttemptAt: string | null;
  lastFailure: string | null;
  completedAt: string | null;
  imagesDeleted: number;
  valuesDeleted: number;
}

export interface AuditLog {
  id: number;
  userName: string;
  action: string;
  entityType: string;
  entityId: string | null;
  previousValue: string | null;
  newValue: string | null;
  timestamp: string;
  ipAddress: string | null;
}

export interface CountByKey {
  key: string;
  count: number;
}

export interface Dashboard {
  totalSessions: number;
  sessionsToday: number;
  inProgress: number;
  completed: number;
  manualReview: number;
  failed: number;
  cancelled: number;
  completionRate: number;
  byStatus: CountByKey[];
  byCurrentStation: CountByKey[];
  byWorkflowVersion: CountByKey[];
  activeWorkflowVersion: number;
  hasDraft: boolean;
  recentSessions: AdminSessionSummary[];
  processingServiceStatus: string;
  expired: number;
  pendingReview: number;
  infoRequested: number;
  evidenceRetentionDays: number;
  sessionIdleTimeoutMinutes: number;
  purgePending?: number;
  purgeFailed?: number;
  purgeFailures?: AdminSessionSummary[] | null;
}

export interface HealthReport {
  status: string;
  checks: Record<string, { status: string; description: string | null }>;
}

/** Normalised API error (from RFC 7807 problem responses). */
export class ApiError extends Error {
  constructor(
    public readonly status: number,
    public readonly code: string,
    message: string,
    public readonly fieldErrors: Record<string, string[]> = {},
  ) {
    super(message);
  }
}

// Phase 5 stage 4: applicant requirement capture (server computed; the client renders it)
export type RequirementSideStatus = 'PENDING' | 'CAPTURED' | 'VERIFIED' | 'NEEDS_RECAPTURE' | 'MANUAL_REVIEW' | 'FAILED' | 'SKIPPED';
export type RequirementItemState = 'NOT_STARTED' | 'IN_PROGRESS' | 'COMPLETE' | 'NEEDS_RECAPTURE' | 'FAILED' | 'NOT_NEEDED' | 'SKIPPED' | 'UNVERIFIED';

export interface RequirementSide {
  sideKey: string;
  label: string;
  instruction: string | null;
  sequence: number;
  isRequired: boolean;
  status: RequirementSideStatus;
  attemptsUsed: number;
  remainingAttempts: number;
  canCapture: boolean;
  isRecapture: boolean;
  refusalCode: string | null;
  refusalMessage: string | null;
  evidenceId: string | null;
  lastReasonCode: string | null;
}

/** Server-derived processing state of one requirement (stage 5). OCR extraction is not identity verification. */
export type RequirementProcessingStatus =
  | 'NOT_CAPTURED' | 'CAPTURING' | 'CAPTURED' | 'PROCESSING' | 'VALIDATED' | 'MANUAL_REVIEW' | 'RECAPTURE_REQUIRED' | 'FAILED' | 'SKIPPED' | 'NOT_NEEDED';

export interface RequirementItem {
  key: string;
  name: string;
  documentType: string;
  order: number;
  isRequired: boolean;
  alternativeGroup: string | null;
  instructions: string | null;
  state: RequirementItemState;
  recaptureAllowed: boolean;
  maxAttempts: number;
  isCurrent: boolean;
  sides: RequirementSide[];
  /** Server-decided: the applicant may explicitly skip this optional requirement now. */
  canSkip: boolean;
  processingStatus: RequirementProcessingStatus;
  processingReasons: string[] | null;
}

export interface RequirementNextAction {
  requirementKey: string;
  requirementName: string;
  sideKey: string;
  sideLabel: string;
  isRecapture: boolean;
  /** True when the next step is an optional requirement (the mandatory ones are done). */
  isOptional: boolean;
}

export interface RequirementsOverview {
  usesRequirements: boolean;
  captureOpen: boolean;
  satisfied: boolean;
  blocked: boolean;
  percentComplete: number;
  next: RequirementNextAction | null;
  requirements: RequirementItem[];
}

export interface RequirementCaptureResult {
  session: SessionState;
  requirements: RequirementsOverview;
}

/** One recorded assessment; `problem` is why the backend does not accept it (null when it does). */
export interface AssessmentItem {
  assessment: AssessmentResult;
  label: string;
  problem: string | null;
  /** About an attempt, image or reading the case has moved on from. */
  historical?: boolean;
}

export interface MissingAssessment {
  assessmentType: AssessmentType;
  label: string;
  requirementKey: string | null;
  pageKey: PageKey | null;
}

export interface SourceValue {
  fieldKey: string;
  label: string;
  requirementKey: string;
  documentType: string;
  side: string | null;
  value: string | null;
  status: string | null;
}

export interface CaseAssessments {
  allMandatorySatisfied: boolean;
  items: AssessmentItem[];
  missing: MissingAssessment[];
  sourceValues: SourceValue[];
}

/** An undecided case that still holds images, and when they are deleted. */
export interface PendingOriginal {
  sessionId: string; reference: string; status: string; reviewStatus: string; liveImages: number; lastActivityAt: string;
  deleteAfter: string; extendedUntil: string | null; approachingExpiry: boolean; overdue: boolean;
}
export interface PendingOriginalsList { retentionDays: number; warningDays: number; deletionActive: boolean; cases: PendingOriginal[]; }

/** Answer of the identified-journey page endpoints (no document-type choice exists in this journey). */
export interface IdentityPageResponse {
  status: 'ESTABLISHED' | 'REPLACED' | 'PAGE_ACCEPTED' | 'REFUSED' | 'TECHNICAL_FAILURE';
  code: string;
  documentType: string | null;
  missingPages: string[];
  retryable: boolean;
  replayed: boolean;
  session: SessionState;
}
