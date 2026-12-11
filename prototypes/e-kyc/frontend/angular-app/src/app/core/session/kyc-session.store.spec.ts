import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { KycApiService } from '../api/api.services';
import { AuthStore } from '../auth/auth.store';
import { authInterceptor, errorInterceptor, sessionTokenInterceptor } from '../interceptors/interceptors';
import { ApiError, SessionState, STATION_ORDER, StationState } from '../models/api.models';
import { KycSessionStore } from './kyc-session.store';
import { SessionTokenProvider } from './session-token.provider';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const OTHER_ID = '00000000-1111-2222-3333-444444444444';

function station(key: (typeof STATION_ORDER)[number], i: number, patch: Partial<StationState> = {}): StationState {
  return {
    key, sequence: i + 1, title: key, instructions: '', isEnabled: true, status: 'PENDING', captureType: 'NONE',
    requireBackSide: true, ocrEnabled: true, faceMatchEnabled: true, livenessEnabled: true, retriesUsed: 0, maxRetries: 2,
    timeoutSeconds: 0, startedAt: null, completedAt: null, message: null, ...patch,
  } as StationState;
}

function session(patch: Partial<SessionState> = {}, stationPatch: Partial<Record<string, Partial<StationState>>> = {}): SessionState {
  return {
    id: ID, reference: 'KYC-TEST', status: 'IN_PROGRESS', outcome: 'PENDING', currentStation: 'DOCUMENT_CAPTURE',
    workflowVersionId: 'v', workflowVersion: 1, workflowName: 'Default', progressPercent: 20, isTerminal: false,
    manualReviewRequired: false, expectedCapture: 'DOCUMENT_FRONT', processingPending: false, stationDeadline: null,
    statusMessage: null, documentType: null, createdAt: '', serverTime: '', isDemo: true,
    stations: STATION_ORDER.map((k, i) => station(k, i, stationPatch[k])),
    ...patch,
  } as SessionState;
}

describe('KycSessionStore + HTTP interceptors', () => {
  let store: KycSessionStore;
  let http: HttpTestingController;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(withInterceptors([errorInterceptor, authInterceptor, sessionTokenInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    store = TestBed.inject(KycSessionStore);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  async function createSession(): Promise<void> {
    const p = store.create();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' }).flush({ session: session(), accessToken: 'secret-token' });
    await p;
  }

  it('creates a session, keeps the capability token and exposes the backend stations', async () => {
    await createSession();
    expect(store.reference()).toBe('KYC-TEST');
    expect(store.stations().map((s) => s.key)).toEqual([...STATION_ORDER]);
    expect(TestBed.inject(SessionTokenProvider).tokenFor(ID)).toBe('secret-token');
    expect(JSON.parse(sessionStorage.getItem('ekyc.session')!)).toEqual({ id: ID, token: 'secret-token' });
    expect(store.busy()).toBe(false);
  });

  it('sends the session token only to that session’s endpoints, and never a staff bearer token', async () => {
    TestBed.inject(AuthStore); // even with an auth store present, applicant calls carry no Authorization header
    await createSession();

    const p = store.refresh();
    const req = http.expectOne(`/api/kyc/sessions/${ID}/status`);
    expect(req.request.headers.get('X-KYC-Session-Token')).toBe('secret-token');
    expect(req.request.headers.has('Authorization')).toBe(false);
    req.flush(session());
    await p;

    // A different session id never receives this tab's token.
    TestBed.inject(KycApiService).getSession(OTHER_ID).subscribe({ error: () => undefined });
    const other = http.expectOne(`/api/kyc/sessions/${OTHER_ID}/status`);
    expect(other.request.headers.has('X-KYC-Session-Token')).toBe(false);
    other.flush(null, { status: 404, statusText: 'Not Found' });
  });

  it('uploads captures as multipart form data with the capture type', async () => {
    await createSession();
    const p = store.capture('DOCUMENT_FRONT', new Blob(['x'], { type: 'image/jpeg' }));
    const req = http.expectOne(`/api/kyc/sessions/${ID}/capture`);
    const body = req.request.body as FormData;
    expect(body.get('captureType')).toBe('DOCUMENT_FRONT');
    expect((body.get('file') as File).name).toBe('document_front.jpg');
    req.flush(session({ expectedCapture: 'DOCUMENT_BACK' }));
    expect((await p).expectedCapture).toBe('DOCUMENT_BACK');
  });

  it('maps ProblemDetails failures to ApiError with the server code', async () => {
    await createSession();
    const p = store.capture('SELFIE', new Blob(['x']));
    http.expectOne(`/api/kyc/sessions/${ID}/capture`).flush(
      { title: 'Capture not expected at this step', code: 'CAPTURE_NOT_EXPECTED' },
      { status: 409, statusText: 'Conflict' },
    );
    const err = await p.catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).code).toBe('CAPTURE_NOT_EXPECTED');
    expect(store.error()?.status).toBe(409);
    expect(store.busy()).toBe(false);
  });

  it('maps network failures and rate limiting to friendly errors', async () => {
    await createSession();
    const p1 = store.refresh();
    http.expectOne(`/api/kyc/sessions/${ID}/status`).error(new ProgressEvent('error'), { status: 0 });
    expect(((await p1.catch((e: unknown) => e)) as ApiError).code).toBe('NETWORK_ERROR');

    const p2 = store.refresh();
    http.expectOne(`/api/kyc/sessions/${ID}/status`).flush(null, { status: 429, statusText: 'Too Many Requests' });
    expect(((await p2.catch((e: unknown) => e)) as ApiError).code).toBe('RATE_LIMITED');
  });

  it('flags a backend-scheduled retry when a verification station’s retry counter increases', async () => {
    await createSession();
    const p = store.capture('DOCUMENT_BACK', new Blob(['x']));
    http.expectOne(`/api/kyc/sessions/${ID}/capture`).flush(
      session({ statusMessage: 'Please capture again' }, { DOCUMENT_VERIFICATION: { retriesUsed: 1 } }),
    );
    await p;
    expect(store.retryScheduled()).toBe(true);

    const p2 = store.refresh();
    http.expectOne(`/api/kyc/sessions/${ID}/status`).flush(session({}, { DOCUMENT_VERIFICATION: { retriesUsed: 1 } }));
    await p2;
    expect(store.retryScheduled()).toBe(false);
  });

  it('resumes a session after reload and forgets an unusable token', async () => {
    TestBed.inject(SessionTokenProvider).set(ID, 'secret-token');
    const ok = store.resume();
    http.expectOne(`/api/kyc/sessions/${ID}/status`).flush(session({ reference: 'KYC-RESUMED' }));
    expect((await ok)?.reference).toBe('KYC-RESUMED');

    const gone = store.resume();
    http.expectOne(`/api/kyc/sessions/${ID}/status`).flush({ code: 'SESSION_NOT_FOUND' }, { status: 404, statusText: 'Not Found' });
    expect(await gone).toBeNull();
    expect(sessionStorage.getItem('ekyc.session')).toBeNull();
  });

  it('commands without a session fail fast without calling the API', async () => {
    await expect(store.refresh()).rejects.toMatchObject({ code: 'NO_SESSION' });
  });

  it('reset clears the session, token and errors', async () => {
    await createSession();
    store.reset();
    expect(store.hasSession()).toBe(false);
    expect(TestBed.inject(SessionTokenProvider).stored).toBeNull();
    // Without a session or workflow the navigator still shows the full six-station line.
    expect(store.stations().every((s) => s.status === 'PENDING')).toBe(true);
    expect(store.stations().length).toBe(6);
  });

  it('loads the public active workflow without staff credentials', async () => {
    const p = store.loadWorkflow();
    const req = http.expectOne('/api/workflows/active');
    expect(req.request.headers.has('X-Skip-Auth')).toBe(false); // stripped by the auth interceptor
    expect(req.request.headers.has('Authorization')).toBe(false);
    req.flush({ versionId: 'v', versionNumber: 4, workflowName: 'Default', stations: STATION_ORDER.map((k, i) => ({ key: k, sequence: i + 1, title: k, isEnabled: k !== 'SELFIE_CAPTURE' })) });
    await p;
    expect(store.stations().find((s) => s.key === 'SELFIE_CAPTURE')?.status).toBe('SKIPPED');
  });
});
