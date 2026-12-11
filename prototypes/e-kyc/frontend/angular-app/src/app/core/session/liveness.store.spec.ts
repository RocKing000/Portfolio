import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { errorInterceptor, sessionTokenInterceptor } from '../interceptors/interceptors';
import { LivenessStatus, SessionState } from '../models/api.models';
import { KycSessionStore } from './kyc-session.store';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const CHALLENGE = '9a1b2c3d-0000-4000-8000-000000000001';
const BASE = `/api/kyc/sessions/${ID}/liveness`;

function status(patch: Partial<LivenessStatus> = {}): LivenessStatus {
  return {
    enabled: true, state: 'FINAL', outcome: 'INCONCLUSIVE', reasonCodes: ['PAD_UNAVAILABLE'], message: 'Liveness could not be confirmed.',
    challengeCompleted: true, identityMatched: false, attemptsUsed: 1, maxAttempts: 3, canRetry: false, contractVersion: 'liveness-outcome/1.0', ...patch,
  };
}

describe('KycSessionStore: liveness relay', () => {
  let store: KycSessionStore;
  let http: HttpTestingController;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(withInterceptors([errorInterceptor, sessionTokenInterceptor])), provideHttpClientTesting()],
    });
    store = TestBed.inject(KycSessionStore);
    http = TestBed.inject(HttpTestingController);
    store.session.set({ id: ID, reference: 'R', status: 'IN_PROGRESS', currentStation: 'SELFIE_CAPTURE', isTerminal: false, stations: [] } as unknown as SessionState);
  });

  afterEach(() => http.verify());

  it('shows the server status as received and never derives success locally', async () => {
    const p = store.loadLivenessStatus();
    http.expectOne(`${BASE}/status`).flush(status({ outcome: 'RETRY_REQUIRED', challengeCompleted: false, canRetry: true }));
    const s = await p;
    expect(s?.outcome).toBe('RETRY_REQUIRED');
    expect(store.liveness()?.identityMatched).toBe(false);
  });

  it('treats an unreachable status endpoint as "unknown", not as enabled or confirmed', async () => {
    const p = store.loadLivenessStatus();
    http.expectOne(`${BASE}/status`).flush({ title: 'down' }, { status: 503, statusText: 'Service Unavailable' });
    expect(await p).toBeNull();
    expect(store.liveness()).toBeNull();
  });

  it('sends one frame with its sequence number and no result of its own, and applies a returned session', async () => {
    const p = store.submitLivenessFrame(CHALLENGE, 7, new Blob(['a']));
    const req = http.expectOne(`${BASE}/stream/${CHALLENGE}/frames`);
    const body = req.request.body as FormData;
    expect([...body.keys()]).toEqual(['sequence', 'frame']);
    expect(body.get('sequence')).toBe('7');
    req.flush({
      liveness: { challengeId: CHALLENGE, outcome: 'INCONCLUSIVE' },
      session: { id: ID, reference: 'R', status: 'MANUAL_REVIEW', currentStation: 'VERIFICATION_RESULT', isTerminal: false, stations: [] },
    });
    expect((await p).liveness.outcome).toBe('INCONCLUSIVE');
    expect(store.session()?.status).toBe('MANUAL_REVIEW');
    expect(store.busy()).toBe(false); // continuous frames never lock the screen
  });

  it('surfaces a rejected frame as an error and leaves the session as it was', async () => {
    const p = store.submitLivenessFrame(CHALLENGE, 1, new Blob(['a']));
    http.expectOne(`${BASE}/stream/${CHALLENGE}/frames`).flush({ code: 'CHALLENGE_ALREADY_USED' }, { status: 409, statusText: 'Conflict' });
    await expect(p).rejects.toBeDefined();
    expect(store.session()?.currentStation).toBe('SELFIE_CAPTURE');
  });

  it('clears the liveness display when the session is reset', () => {
    store.liveness.set(status());
    store.reset();
    expect(store.liveness()).toBeNull();
  });
});
