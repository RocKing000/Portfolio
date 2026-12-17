import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { authInterceptor, errorInterceptor, sessionTokenInterceptor } from '../interceptors/interceptors';
import { ApiError, IdentityPageResponse, RequirementsOverview, SessionState } from '../models/api.models';
import { KycSessionStore } from './kyc-session.store';

/** The store against the identified-journey endpoints. The server's answers are scripted here; no document is recognised. */
const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const BASE = `/api/kyc/sessions/${ID}`;

const session = (patch: Partial<SessionState> = {}): SessionState =>
  ({ id: ID, reference: 'KYC-TEST', status: 'IN_PROGRESS', currentStation: 'DOCUMENT_CAPTURE', usesRequirements: true, stations: [], ...patch }) as SessionState;

type Side = [key: string, status: 'PENDING' | 'CAPTURED' | 'NEEDS_RECAPTURE'];

function overview(documentType: string, sides: Side[], next: string | null, key = 'IDENTITY_DOCUMENT'): RequirementsOverview {
  return {
    captureOpen: next !== null,
    next: next === null ? null : { requirementKey: key, requirementName: 'Identity document', sideKey: next },
    requirements: [{
      key, name: 'Identity document', documentType, isRequired: true, alternativeGroup: null, state: 'IN_PROGRESS',
      sides: sides.map(([sideKey, status], i) => ({ sideKey, label: sideKey, sequence: i + 1, status, attemptsUsed: 0, canCapture: status !== 'CAPTURED' })),
    }],
  } as unknown as RequirementsOverview;
}

const answer = (patch: Partial<IdentityPageResponse>): IdentityPageResponse => ({
  status: 'ESTABLISHED', code: 'ESTABLISHED', documentType: 'PAN', missingPages: [], retryable: false, replayed: false, session: session(), ...patch,
});

describe('KycSessionStore: identified journey', () => {
  let store: KycSessionStore;
  let http: HttpTestingController;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(withInterceptors([errorInterceptor, authInterceptor, sessionTokenInterceptor])), provideHttpClientTesting()],
    });
    store = TestBed.inject(KycSessionStore);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const tick = () => new Promise((r) => setTimeout(r));

  async function open(o: RequirementsOverview): Promise<void> {
    const created = store.create();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' }).flush({ session: session(), accessToken: 'secret-token' });
    await created;
    const loaded = store.loadRequirements();
    http.expectOne(`${BASE}/requirements`).flush(o);
    await loaded;
  }

  const image = () => new Blob(['x'], { type: 'image/jpeg' });

  function send(blob = image()): Promise<SessionState | ApiError> {
    return store.captureRequirement(store.captureTarget()!, blob).catch((e: ApiError) => e);
  }

  const page = (which: 'primary' | 'additional'): TestRequest => http.expectOne({ method: 'POST', url: `${BASE}/identity-document/${which}` });

  async function reload(o: RequirementsOverview): Promise<void> {
    await tick();
    http.expectOne(`${BASE}/requirements`).flush(o);
  }

  const unknown = () => overview('ANY_SUPPORTED', [['ANY_PAGE', 'PENDING']], 'ANY_PAGE');

  it('sends the first page to the primary endpoint with a file, a key and the session token, and names no document type', async () => {
    await open(unknown());
    expect(store.documentChoices()).toEqual([]);
    const p = send();
    const req = page('primary');
    expect(req.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(req.request.headers.get('X-KYC-Session-Token')).toBe('secret-token');
    expect([...(req.request.body as FormData).keys()]).toEqual(['file']);
    req.flush(answer({ session: session({ currentStation: 'SELFIE_CAPTURE' }) }));
    await reload(overview('PAN', [['FRONT', 'CAPTURED']], null));
    expect(((await p) as SessionState).currentStation).toBe('SELFIE_CAPTURE');
    expect(store.session()?.currentStation).toBe('SELFIE_CAPTURE');
    expect(store.error()).toBeNull();
  });

  it.each([
    ['AADHAAR', 'FRONT', 'BACK'],
    ['PASSPORT', 'INFO_PAGE', 'ADDRESS_PAGE'],
  ])('shows the missing page of %s and sends it to the additional endpoint', async (type, first, second) => {
    await open(unknown());
    const p = send();
    page('primary').flush(answer({ documentType: type, missingPages: [second] }));
    await reload(overview(type, [[first, 'CAPTURED'], [second, 'PENDING']], second));
    await p;
    expect(store.captureTarget()?.side.sideKey).toBe(second);

    const q = send();
    page('additional').flush(answer({ status: 'PAGE_ACCEPTED', code: 'PAGE_ACCEPTED', documentType: type }));
    await reload(overview(type, [[first, 'CAPTURED'], [second, 'CAPTURED']], null));
    await q;
    expect(store.captureTarget()).toBeNull();
  });

  it('sends the first page to the primary endpoint again when a reviewer asks for a known document once more', async () => {
    await open(overview('AADHAAR', [['FRONT', 'NEEDS_RECAPTURE'], ['BACK', 'NEEDS_RECAPTURE']], 'FRONT'));
    const p = send();
    page('primary').flush(answer({ documentType: 'AADHAAR', missingPages: ['BACK'] }));
    await reload(overview('AADHAAR', [['FRONT', 'CAPTURED'], ['BACK', 'PENDING']], 'BACK'));
    await p;
  });

  it.each([
    ['UNCERTAIN_TYPE', /could not tell what this page is/i],
    ['UNSUPPORTED_DOCUMENT', /cannot accept/i],
  ])('reports %s as its own message and changes no progress', async (code, wording) => {
    await open(unknown());
    const p = send();
    page('primary').flush(answer({ status: 'REFUSED', code, documentType: null, retryable: true }));
    await reload(unknown());
    const error = (await p) as ApiError;
    expect([error.status, error.code]).toEqual([409, code]);
    expect(error.message).toMatch(wording);
    expect(error.message).not.toMatch(/something went wrong|right now/i);
    expect(store.captureTarget()?.side.sideKey).toBe('ANY_PAGE');
  });

  it('words another document sent as the second page as a wrong page, not as an unsupported document', async () => {
    await open(overview('AADHAAR', [['FRONT', 'CAPTURED'], ['BACK', 'PENDING']], 'BACK'));
    const p = send();
    page('additional').flush(answer({ status: 'REFUSED', code: 'NOT_ACCEPTED_BY_WORKFLOW', documentType: 'AADHAAR' }));
    await reload(overview('AADHAAR', [['FRONT', 'CAPTURED'], ['BACK', 'PENDING']], 'BACK'));
    const error = (await p) as ApiError;
    expect(error.message).toMatch(/not the page we are waiting for/i);
  });

  it('reports 503 as a technical failure, never as a finding about the document', async () => {
    await open(unknown());
    const p = send();
    page('primary').flush(answer({ status: 'TECHNICAL_FAILURE', code: 'UNAVAILABLE', documentType: null, retryable: true }), { status: 503, statusText: 'Unavailable' });
    const error = (await p) as ApiError;
    expect(error.status).toBe(503);
    expect(error.message).toMatch(/could not look at this page right now/i);
    expect(error.message).not.toMatch(/cannot accept|could not tell/i);
    expect(store.captureTarget()?.side.sideKey).toBe('ANY_PAGE');
  });

  it('on a conflict reads where the journey stands and submits nothing again', async () => {
    await open(unknown());
    const p = send();
    page('primary').flush(answer({ status: 'REFUSED', code: 'CONCURRENT_UPDATE', documentType: null }), { status: 409, statusText: 'Conflict' });
    await reload(overview('AADHAAR', [['FRONT', 'CAPTURED'], ['BACK', 'PENDING']], 'BACK'));
    const error = (await p) as ApiError;
    expect([error.status, error.code]).toEqual([409, 'CONCURRENT_UPDATE']);
    expect(error.message).toMatch(/changed at the same time/i);
    http.expectNone(`${BASE}/identity-document/primary`);
    expect(store.captureTarget()?.side.sideKey).toBe('BACK'); // the server's route, not the refused page
  });

  it('reuses the key only when the same image is sent again after no answer arrived', async () => {
    await open(unknown());
    const blob = image();
    const first = send(blob);
    const lost = page('primary');
    const key = lost.request.headers.get('Idempotency-Key');
    lost.error(new ProgressEvent('error'), { status: 0 });
    expect(((await first) as ApiError).code).toBe('NETWORK_ERROR');

    const second = send(blob);
    const retried = page('primary');
    expect(retried.request.headers.get('Idempotency-Key')).toBe(key);
    retried.flush(answer({ replayed: true, status: 'REFUSED', code: 'UNCERTAIN_TYPE', documentType: null }));
    await reload(unknown());
    await second;

    const third = send(blob); // answered now: a further attempt is a new one
    const fresh = page('primary');
    expect(fresh.request.headers.get('Idempotency-Key')).not.toBe(key);
    fresh.flush(answer({}));
    await reload(overview('PAN', [['FRONT', 'CAPTURED']], null));
    await third;
  });

  it('keeps using the requirement and legacy capture endpoints for sessions that do not identify their document', async () => {
    await open(overview('PAN', [['FRONT', 'PENDING']], 'FRONT', 'PAN_ID'));
    const p = send();
    http.expectOne({ method: 'POST', url: `${BASE}/requirements/PAN_ID/sides/FRONT/capture` })
      .flush({ session: session(), requirements: overview('PAN', [['FRONT', 'CAPTURED']], null, 'PAN_ID') });
    await p;

    const q = store.capture('DOCUMENT_FRONT', image());
    http.expectOne({ method: 'POST', url: `${BASE}/capture` }).flush(session());
    await q;
  });
});
