import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import {
  CaptureCheck,
  IdentityPageResponse,
  CaptureCheckTarget,
  CaptureMethod,
  ActiveWorkflow,
  AdminSessionDetail,
  AdminSessionSummary,
  AuditLog,
  CreateSessionResponse,
  LivenessStatus,
  LivenessStreamResult,
  Dashboard,
  DeleteEvidenceResponse,
  EvidenceType,
  HealthReport,
  KycResult,
  LoginResponse,
  OcrResult,
  OcrText,
  PagedResult,
  ReviewActionRequest,
  ReviewContext,
  ReviewQueueItem,
  ReviewRecord,
  ReviewStatus,
  SessionEvent,
  SessionState,
  SessionStatus,
  StartSessionRequest,
  StationConfiguration,
  StationKey,
  UnmaskIdentifierRequest,
  UnmaskIdentifierResponse,
  UpdateStationRequest,
  UserInfo,
  CloneWorkflowRequest,
  CreateWorkflowRequest,
  SetRequirementsRequest,
  WorkflowDefinition,
  WorkflowValidationReport,
  RequirementCaptureResult,
  RequirementsOverview,
  WorkflowVersion,
  WorkflowVersionSummary,
  ExpiredPurge,
  ReviewAgeing,
  CaseAssessments, PendingOriginal, PendingOriginalsList } from '../models/api.models';

/** Applicant KYC session endpoints. The session token header is added by the session-token interceptor. */
@Injectable({ providedIn: 'root' })
export class KycApiService {
  private readonly http = inject(HttpClient);
  private readonly base = '/api/kyc/sessions';

  createSession(): Observable<CreateSessionResponse> {
    return this.http.post<CreateSessionResponse>(this.base, null);
  }

  getSession(id: string): Observable<SessionState> {
    return this.http.get<SessionState>(`${this.base}/${id}/status`);
  }

  startSession(id: string, request: StartSessionRequest): Observable<SessionState> {
    return this.http.post<SessionState>(`${this.base}/${id}/start`, request);
  }

  capture(id: string, captureType: EvidenceType, image: Blob, captureMethod?: CaptureMethod): Observable<SessionState> {
    const form = new FormData();
    if (captureMethod) form.append('captureMethod', captureMethod);
    form.append('captureType', captureType);
    form.append('file', image, `${captureType.toLowerCase()}.jpg`);
    return this.http.post<SessionState>(`${this.base}/${id}/capture`, form);
  }

  /** Whether one camera frame is worth uploading. The server stores nothing from this call. */
  captureCheck(id: string, target: CaptureCheckTarget, image: Blob): Observable<CaptureCheck> {
    const form = new FormData();
    form.append('selfie', String(target.selfie));
    if (target.requirementKey) form.append('requirementKey', target.requirementKey);
    if (target.sideKey) form.append('sideKey', target.sideKey);
    form.append('file', image, 'frame.jpg');
    return this.http.post<CaptureCheck>(`${this.base}/${id}/capture-check`, form);
  }

  requirements(id: string): Observable<RequirementsOverview> {
    return this.http.get<RequirementsOverview>(`${this.base}/${id}/requirements`);
  }

  /** The requirement and side come from the server's overview; the server validates both again against the session snapshot. */
  captureRequirement(id: string, requirementKey: string, sideKey: string, expectedAttempt: number, image: Blob,
                     captureMethod?: CaptureMethod): Observable<RequirementCaptureResult> {
    const form = new FormData();
    if (captureMethod) form.append('captureMethod', captureMethod);
    form.append('expectedAttempt', String(expectedAttempt));
    form.append('file', image, `${requirementKey.toLowerCase()}-${sideKey.toLowerCase()}.jpg`);
    return this.http.post<RequirementCaptureResult>(
      `${this.base}/${id}/requirements/${encodeURIComponent(requirementKey)}/sides/${encodeURIComponent(sideKey)}/capture`, form);
  }

  /** Identified journey: the applicant sends a page; the server decides the document type and role. The key makes a retry safe. */
  identityPage(id: string, kind: 'primary' | 'additional', image: Blob, idempotencyKey: string): Observable<IdentityPageResponse> {
    const form = new FormData();
    form.append('file', image, 'page.jpg');
    return this.http.post<IdentityPageResponse>(`${this.base}/${id}/identity-document/${kind}`, form, { headers: { 'Idempotency-Key': idempotencyKey } });
  }

  /** Explicit, server-validated skip of an optional requirement (or optional group). Never applied locally. */
  skipRequirement(id: string, requirementKey: string): Observable<RequirementCaptureResult> {
    return this.http.post<RequirementCaptureResult>(`${this.base}/${id}/requirements/${encodeURIComponent(requirementKey)}/skip`, {});
  }

  livenessStatus(id: string): Observable<LivenessStatus> {
    return this.http.get<LivenessStatus>(`${this.base}/${id}/liveness/status`);
  }

  /** Lets the server measure the document portraits while the selfie step is under way. Returns nothing. */
  faceMatchPrepare(id: string): Observable<void> {
    return this.http.post<void>(`${this.base}/${id}/face-match/prepare`, null);
  }

  livenessStreamStart(id: string): Observable<LivenessStreamResult> {
    return this.http.post<LivenessStreamResult>(`${this.base}/${id}/liveness/stream`, null);
  }

  /** One unmirrored frame. The server runs the challenge and takes the selfie itself. */
  livenessStreamFrame(id: string, challengeId: string, sequence: number, frame: Blob): Observable<LivenessStreamResult> {
    const form = new FormData();
    form.append('sequence', String(sequence));
    form.append('frame', frame, 'frame.jpg');
    return this.http.post<LivenessStreamResult>(`${this.base}/${id}/liveness/stream/${challengeId}/frames`, form);
  }

  livenessAssist(id: string, frame: Blob): Observable<LivenessStreamResult> {
    const form = new FormData();
    form.append('frame', frame, 'frame.jpg');
    return this.http.post<LivenessStreamResult>(`${this.base}/${id}/liveness/assist`, form);
  }

  retryProcessing(id: string): Observable<SessionState> {
    return this.http.post<SessionState>(`${this.base}/${id}/process`, null);
  }

  cancel(id: string, reason?: string): Observable<SessionState> {
    return this.http.post<SessionState>(`${this.base}/${id}/cancel`, { reason: reason ?? null });
  }

  getEvents(id: string): Observable<SessionEvent[]> {
    return this.http.get<SessionEvent[]>(`${this.base}/${id}/events`);
  }

  getResult(id: string): Observable<KycResult> {
    return this.http.get<KycResult>(`${this.base}/${id}/result`);
  }
}

@Injectable({ providedIn: 'root' })
export class WorkflowApiService {
  private readonly http = inject(HttpClient);
  private readonly base = '/api/workflows';

  getActivePublic(): Observable<ActiveWorkflow> {
    return this.http.get<ActiveWorkflow>(`${this.base}/active`, { headers: { 'X-Skip-Auth': '1' } });
  }

  getActive(): Observable<WorkflowVersion> {
    return this.http.get<WorkflowVersion>(`${this.base}/active`);
  }

  getVersions(): Observable<WorkflowVersionSummary[]> {
    return this.http.get<WorkflowVersionSummary[]>(`${this.base}/versions`);
  }

  getVersion(id: string): Observable<WorkflowVersion> {
    return this.http.get<WorkflowVersion>(`${this.base}/${id}`);
  }

  createDraft(notes: string | null, workflowDefinitionId: string | null = null): Observable<WorkflowVersion> {
    return this.http.post<WorkflowVersion>(`${this.base}/drafts`, { notes, workflowDefinitionId });
  }

  getDefinitions(): Observable<WorkflowDefinition[]> {
    return this.http.get<WorkflowDefinition[]>(`${this.base}/definitions`);
  }

  createWorkflow(request: CreateWorkflowRequest): Observable<WorkflowVersion> {
    return this.http.post<WorkflowVersion>(this.base, request);
  }

  updateMetadata(definitionId: string, name: string, description: string | null): Observable<WorkflowDefinition> {
    return this.http.put<WorkflowDefinition>(`${this.base}/definitions/${definitionId}`, { name, description });
  }

  setDefault(definitionId: string): Observable<WorkflowDefinition> {
    return this.http.post<WorkflowDefinition>(`${this.base}/definitions/${definitionId}/default`, {});
  }

  setRequirements(versionId: string, request: SetRequirementsRequest): Observable<WorkflowVersion> {
    return this.http.put<WorkflowVersion>(`${this.base}/${versionId}/requirements`, request);
  }

  validate(versionId: string): Observable<WorkflowValidationReport> {
    return this.http.post<WorkflowValidationReport>(`${this.base}/${versionId}/validate`, {});
  }

  clone(versionId: string, request: CloneWorkflowRequest): Observable<WorkflowVersion> {
    return this.http.post<WorkflowVersion>(`${this.base}/${versionId}/clone`, request);
  }

  retire(versionId: string): Observable<WorkflowVersion> {
    return this.http.post<WorkflowVersion>(`${this.base}/${versionId}/retire`, {});
  }

  updateStation(versionId: string, key: StationKey, request: UpdateStationRequest): Observable<StationConfiguration> {
    return this.http.put<StationConfiguration>(`${this.base}/${versionId}/stations/${key}`, request);
  }

  publish(versionId: string, notes: string | null): Observable<WorkflowVersion> {
    return this.http.post<WorkflowVersion>(`${this.base}/${versionId}/publish`, { notes });
  }

  discard(versionId: string): Observable<void> {
    return this.http.delete<void>(`${this.base}/${versionId}`);
  }
}

@Injectable({ providedIn: 'root' })
export class AdminApiService {
  private readonly http = inject(HttpClient);

  dashboard(): Observable<Dashboard> {
    return this.http.get<Dashboard>('/api/admin/dashboard');
  }

  pendingOriginals(): Observable<PendingOriginalsList> {
    return this.http.get<PendingOriginalsList>('/api/admin/retention/pending-originals');
  }

  extendOriginals(sessionId: string, justification: string, days: number): Observable<PendingOriginal> {
    return this.http.post<PendingOriginal>(`/api/admin/sessions/${sessionId}/originals-extension`, { justification, days });
  }

  sessions(query: { status?: SessionStatus | ''; search?: string; page?: number; pageSize?: number }): Observable<PagedResult<AdminSessionSummary>> {
    let params = new HttpParams().set('page', query.page ?? 1).set('pageSize', query.pageSize ?? 20);
    if (query.status) params = params.set('status', query.status);
    if (query.search) params = params.set('search', query.search);
    return this.http.get<PagedResult<AdminSessionSummary>>('/api/admin/sessions', { params });
  }

  session(id: string): Observable<AdminSessionDetail> {
    return this.http.get<AdminSessionDetail>(`/api/admin/sessions/${id}`);
  }

  evidence(sessionId: string, evidenceId: string): Observable<Blob> {
    return this.http.get(`/api/admin/sessions/${sessionId}/evidence/${evidenceId}`, { responseType: 'blob' });
  }

  /** Controlled deletion (Administrator only). Omit evidenceId to delete every image of the session. */
  placeRetentionHold(sessionId: string, reason: string): Observable<ExpiredPurge> {
    return this.http.post<ExpiredPurge>(`/api/admin/sessions/${sessionId}/retention-hold`, { reason });
  }

  liftRetentionHold(sessionId: string): Observable<ExpiredPurge> {
    return this.http.delete<ExpiredPurge>(`/api/admin/sessions/${sessionId}/retention-hold`);
  }

  deleteEvidence(sessionId: string, reason: string, evidenceId?: string): Observable<DeleteEvidenceResponse> {
    return this.http.post<DeleteEvidenceResponse>(`/api/admin/sessions/${sessionId}/evidence/deletions`, { reason, evidenceId: evidenceId ?? null });
  }

  /** Every OCR result of a session (all attempts); primary identifiers are masked. */
  ocrResults(sessionId: string): Observable<OcrResult[]> {
    return this.http.get<OcrResult[]>(`/api/admin/sessions/${sessionId}/ocr`);
  }

  /**
   * Administrator only: reveals one full identifier (never Aadhaar) with a recorded reason. The response is no-store;
   * callers keep it in memory only and hide it after `expiresInSeconds`.
   */
  unmaskIdentifier(sessionId: string, resultId: string, request: UnmaskIdentifierRequest): Observable<UnmaskIdentifierResponse> {
    return this.http.post<UnmaskIdentifierResponse>(`/api/admin/sessions/${sessionId}/ocr/${resultId}/unmask`, request);
  }

  ocrText(sessionId: string, resultId: string): Observable<OcrText> {
    return this.http.get<OcrText>(`/api/admin/sessions/${sessionId}/ocr/${resultId}/text`);
  }

  unmaskOcrText(sessionId: string, resultId: string, request: { reason: string }): Observable<OcrText> {
    return this.http.post<OcrText>(`/api/admin/sessions/${sessionId}/ocr/${resultId}/text/unmask`, request);
  }

  auditLogs(page = 1, pageSize = 50, entityType?: string): Observable<PagedResult<AuditLog>> {
    let params = new HttpParams().set('page', page).set('pageSize', pageSize);
    if (entityType) params = params.set('entityType', entityType);
    return this.http.get<PagedResult<AuditLog>>('/api/admin/audit-logs', { params });
  }
}

/** Manual review (Administrator and KycOperator). */
@Injectable({ providedIn: 'root' })
export class ReviewApiService {
  private readonly http = inject(HttpClient);

  queue(status: ReviewStatus = 'PENDING', page = 1, pageSize = 20): Observable<PagedResult<ReviewQueueItem>> {
    const params = new HttpParams().set('status', status).set('page', page).set('pageSize', pageSize);
    return this.http.get<PagedResult<ReviewQueueItem>>('/api/reviews/queue', { params });
  }

  ageing(): Observable<ReviewAgeing> {
    return this.http.get<ReviewAgeing>('/api/reviews/ageing');
  }

  context(sessionId: string): Observable<ReviewContext> {
    return this.http.get<ReviewContext>(`/api/reviews/${sessionId}/decision`);
  }

  assessments(sessionId: string): Observable<CaseAssessments> {
    return this.http.get<CaseAssessments>(`/api/reviews/${sessionId}/assessments`);
  }

  refreshAssessments(sessionId: string): Observable<CaseAssessments> {
    return this.http.post<CaseAssessments>(`/api/reviews/${sessionId}/assessments/refresh`, null);
  }

  history(sessionId: string): Observable<ReviewRecord[]> {
    return this.http.get<ReviewRecord[]>(`/api/reviews/${sessionId}`);
  }

  act(sessionId: string, request: ReviewActionRequest): Observable<ReviewRecord> {
    return this.http.post<ReviewRecord>(`/api/reviews/${sessionId}/actions`, request);
  }
}

@Injectable({ providedIn: 'root' })
export class AuthApiService {
  private readonly http = inject(HttpClient);

  login(userName: string, password: string): Observable<LoginResponse> {
    return this.http.post<LoginResponse>('/api/auth/login', { userName, password });
  }

  logout(): Observable<void> {
    return this.http.post<void>('/api/auth/logout', null);
  }

  me(): Observable<UserInfo> {
    return this.http.get<UserInfo>('/api/auth/me');
  }
}

@Injectable({ providedIn: 'root' })
export class HealthApiService {
  private readonly http = inject(HttpClient);

  health(): Observable<HealthReport> {
    return this.http.get<HealthReport>('/health', { headers: { 'X-Skip-Auth': '1' } });
  }
}
