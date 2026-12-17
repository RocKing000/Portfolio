import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { computed, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RequirementChecklistComponent } from '../../features/kyc/requirement-checklist.component';
import { errorInterceptor, sessionTokenInterceptor } from '../interceptors/interceptors';
import {
  RequirementItem, RequirementSide, RequirementsOverview, SessionState, STATION_ORDER, StationState,
} from '../models/api.models';
import { CameraService } from './camera.service';
import { deriveSyncEvent } from './camera-state-machine';
import { KycJourneyController } from './kyc-journey.controller';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const REQ_URL = `/api/kyc/sessions/${ID}/requirements`;
const CAP = (req: string, side: string) => `${REQ_URL}/${req}/sides/${side}/capture`;

function session(patch: Partial<SessionState> = {}): SessionState {
  return {
    id: ID, reference: 'KYC-REQ', status: 'IN_PROGRESS', outcome: 'PENDING', currentStation: 'DOCUMENT_CAPTURE',
    workflowVersionId: 'v', workflowVersion: 2, workflowName: 'Req', progressPercent: 20, isTerminal: false,
    manualReviewRequired: false, expectedCapture: null, processingPending: false, stationDeadline: null,
    statusMessage: null, documentType: null, createdAt: '', serverTime: '', isDemo: true, reviewStatus: 'NOT_REQUIRED',
    usesRequirements: true,
    stations: STATION_ORDER.map((key, i) => ({
      key, sequence: i + 1, title: key, instructions: '', isEnabled: true, status: 'PENDING', captureType: 'NONE',
      requireBackSide: true, ocrEnabled: true, faceMatchEnabled: true, livenessEnabled: true, retriesUsed: 0, maxRetries: 2,
      timeoutSeconds: 0, startedAt: null, completedAt: null, message: null,
    }) as StationState),
    ...patch,
  } as SessionState;
}

function side(sideKey: string, seq: number, patch: Partial<RequirementSide> = {}): RequirementSide {
  return {
    sideKey, label: sideKey === 'FRONT' ? 'Front' : sideKey === 'BACK' ? 'Back' : 'Photo page', instruction: null, sequence: seq, isRequired: true,
    status: 'PENDING', attemptsUsed: 0, remainingAttempts: 2, canCapture: true, isRecapture: false, refusalCode: null, refusalMessage: null,
    evidenceId: null, lastReasonCode: null, ...patch,
  };
}

function item(key: string, order: number, sides: RequirementSide[], patch: Partial<RequirementItem> = {}): RequirementItem {
  return {
    key, name: key === 'AADHAAR_ID' ? 'Aadhaar card' : key === 'PAN_ID' ? 'PAN card' : 'Passport', documentType: key.split('_')[0], order,
    isRequired: true, alternativeGroup: null, instructions: null, state: 'NOT_STARTED', recaptureAllowed: true, maxAttempts: 2,
    isCurrent: false, sides, canSkip: false, processingStatus: 'NOT_CAPTURED', processingReasons: null, ...patch,
  };
}

/** Aadhaar (front, back) then PAN (front): the shape the server returns before any capture. */
function overview(patch: Partial<RequirementsOverview> = {}): RequirementsOverview {
  return {
    usesRequirements: true, captureOpen: true, satisfied: false, blocked: false, percentComplete: 0,
    next: { requirementKey: 'AADHAAR_ID', requirementName: 'Aadhaar card', sideKey: 'FRONT', sideLabel: 'Front', isRecapture: false, isOptional: false },
    requirements: [
      item('AADHAAR_ID', 1, [side('FRONT', 1), side('BACK', 2, { canCapture: false, refusalCode: 'WRONG_SIDE_ORDER' })], { isCurrent: true }),
      item('PAN_ID', 2, [side('FRONT', 1, { canCapture: false, refusalCode: 'REQUIREMENT_OUT_OF_ORDER' })]),
    ],
    ...patch,
  };
}

function fakeCamera() {
  const status = signal<string>('idle');
  return {
    status, error: signal<string | null>(null), stream: signal(null),
    devices: signal([{ deviceId: 'cam-1', label: 'Test camera' }]), activeDeviceId: signal('cam-1'), facingMode: signal('environment'),
    resolution: signal({ width: 1280, height: 720 }), isActive: computed(() => status() === 'active'),
    supportsDeviceSelection: computed(() => false),
    start: vi.fn(async () => { status.set('active'); return true; }),
    stop: vi.fn(() => status.set('idle')),
    switchFacingMode: vi.fn(async () => true), deviceChanges: signal(0), sampleFrame: vi.fn((): unknown => null), switchDevice: vi.fn(async () => true),
    captureFrame: vi.fn(async () => ({ blob: new Blob(['frame'], { type: 'image/jpeg' }), width: 10, height: 10, dataUrl: 'data:' })),
  };
}

const tick = () => new Promise<void>((r) => setTimeout(r, 0));

describe('Requirement-driven applicant journey', () => {
  let ctrl: KycJourneyController;
  let http: HttpTestingController;
  let camera: ReturnType<typeof fakeCamera>;

  beforeEach(() => {
    sessionStorage.clear();
    camera = fakeCamera();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(withInterceptors([errorInterceptor, sessionTokenInterceptor])),
        provideHttpClientTesting(),
        KycJourneyController,
        { provide: CameraService, useValue: camera },
      ],
    });
    ctrl = TestBed.inject(KycJourneyController);
    http = TestBed.inject(HttpTestingController);
    ctrl.setVideoElement({} as HTMLVideoElement);
  });

  afterEach(() => {
    ctrl.ngOnDestroy();
    http.match((r) => r.url.endsWith('/liveness/status')).forEach((r) => r.flush({ enabled: false, state: 'DISABLED' }));
    http.match((r) => r.url.endsWith('/result')).forEach((r) => r.flush({ outcome: 'MANUAL_REVIEW', reviewStatus: 'PENDING' }));
    http.match((r) => r.url.endsWith('/events')).forEach((r) => r.flush([]));
    // Entering the selfie station also lets the server prepare the document portraits (fire and forget).
    http.match((r) => r.url.endsWith('/face-match/prepare')).forEach((r) => r.flush(null, { status: 204, statusText: 'No Content' }));
    http.verify();
  });

  async function begin(state = session(), ov = overview()): Promise<void> {
    const p = ctrl.startCapture();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' }).flush({ session: state, accessToken: 'tok' });
    await tick();
    await tick();
    // The overview is read only after the camera and the session start sequence (capture is closed before that).
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(ov);
    await p;
    await tick();
    ctrl.ready(); // skip the preparation countdown
  }

  async function takePhoto(): Promise<void> {
    await ctrl.capture();
    expect(ctrl.state()).toBe('DOCUMENT_FRONT_PREVIEW');
  }

  it('loads the server overview and follows the server next action (no client-side order or type)', async () => {
    await begin();
    expect(ctrl.store.usesRequirements()).toBe(true);
    expect(ctrl.state()).toBe('DOCUMENT_FRONT_CAPTURE');
    const target = ctrl.store.captureTarget()!;
    expect([target.item.key, target.side.sideKey]).toEqual(['AADHAAR_ID', 'FRONT']);
    expect(ctrl.guidance().headline).toContain('FRONT of Aadhaar card');
  });

  it('uploads to the requirement and side the server expects and returns to capture for the next side', async () => {
    await begin();
    await takePhoto();
    const p = ctrl.confirm();
    const req = http.expectOne(CAP('AADHAAR_ID', 'FRONT'));
    expect((req.request.body as FormData).get('expectedAttempt')).toBe('0');
    expect((req.request.body as FormData).get('captureType')).toBeNull(); // the client never sends a document type
    const next = overview({
      next: { requirementKey: 'AADHAAR_ID', requirementName: 'Aadhaar card', sideKey: 'BACK', sideLabel: 'Back', isRecapture: false, isOptional: false },
      percentComplete: 33,
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', attemptsUsed: 1, remainingAttempts: 1, isRecapture: true }), side('BACK', 2)], { isCurrent: true, state: 'IN_PROGRESS' }),
        item('PAN_ID', 2, [side('FRONT', 1, { canCapture: false })]),
      ],
    });
    req.flush({ session: session(), requirements: next });
    await p;

    expect(ctrl.state()).toBe('DOCUMENT_FRONT_CAPTURE'); // stayed on the capture camera, no OCR animation
    const target = ctrl.store.captureTarget()!;
    expect([target.item.key, target.side.sideKey]).toEqual(['AADHAAR_ID', 'BACK']);
    expect(ctrl.guidance().headline).toContain('BACK of Aadhaar card');

    await takePhoto();
    const p2 = ctrl.confirm();
    const backReq = http.expectOne(CAP('AADHAAR_ID', 'BACK'));
    expect((backReq.request.body as FormData).get('expectedAttempt')).toBe('0');
    backReq.flush({ session: session(), requirements: overview() });
    await p2;
  });

  it('moves on with the station once the server reports documents complete', async () => {
    await begin();
    await takePhoto();
    const p = ctrl.confirm();
    http.expectOne(CAP('AADHAAR_ID', 'FRONT')).flush({
      session: session({ currentStation: 'SELFIE_CAPTURE', expectedCapture: 'SELFIE' }),
      requirements: overview({ captureOpen: false, satisfied: true, next: null, percentComplete: 100 }),
    });
    await p;
    expect(ctrl.state()).toBe('SELFIE_PREPARATION'); // selfie stays outside the document requirements
    expect(ctrl.store.captureTarget()).toBeNull();
  });

  it('sends the current picture as a request for a person, with no local or reading check, and tells the applicant', async () => {
    await begin();
    const p = ctrl.askPersonForDocument();
    await tick();
    const req = http.expectOne(CAP('AADHAAR_ID', 'FRONT'));
    expect((req.request.body as FormData).get('captureMethod')).toBe('ASSISTED_REVIEW');
    expect(camera.captureFrame).toHaveBeenCalledTimes(1);
    req.flush({
      session: session({ currentStation: 'SELFIE_CAPTURE', expectedCapture: 'SELFIE', manualReviewRequired: true }),
      requirements: overview({ captureOpen: false, satisfied: true, next: null, percentComplete: 100 }),
    });
    await p;
    expect(ctrl.state()).toBe('SELFIE_PREPARATION');
    expect(ctrl.notice()).toBe('A person will check your document.');
  });

  it('does not claim a person will check anything when the server refused the request', async () => {
    await begin();
    const p = ctrl.askPersonForDocument();
    await tick();
    http.expectOne(CAP('AADHAAR_ID', 'FRONT')).flush({ code: 'SIDE_LOCKED', title: 'A person will check this document.' },
      { status: 409, statusText: 'Conflict' });
    await tick();
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(overview());
    await p;
    expect(ctrl.state()).toBe('DOCUMENT_FRONT_CAPTURE');
    expect(ctrl.notice()).not.toBe('A person will check your document.');
  });

  it('knows from the server that the time limit passed, and still lets the applicant ask a person', async () => {
    await begin(session({ captureTimedOut: true }));
    expect(ctrl.captureTimedOut()).toBe(true);
    expect(ctrl.manualOffered()).toBe(false);
    const p = ctrl.askPersonForDocument();
    await tick();
    http.expectOne(CAP('AADHAAR_ID', 'FRONT')).flush({ session: session({ captureTimedOut: true }), requirements: overview() });
    await p;
  });

  it('shows the server message on a refusal, re-reads the overview and returns to capture', async () => {
    await begin();
    await takePhoto();
    const p = ctrl.confirm();
    http.expectOne(CAP('AADHAAR_ID', 'FRONT')).flush(
      { code: 'STALE_CAPTURE', title: 'This document changed since the page was loaded. Refresh and try again.' },
      { status: 409, statusText: 'Conflict' });
    await tick();
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(overview());
    await p;
    expect(ctrl.notice()).toContain('changed since the page was loaded');
    expect(ctrl.state()).toBe('DOCUMENT_FRONT_CAPTURE');
    expect(ctrl.store.session()?.currentStation).toBe('DOCUMENT_CAPTURE');
  });

  it('ignores a second confirm while an upload is in flight (no duplicate request)', async () => {
    await begin();
    await takePhoto();
    const first = ctrl.confirm();
    const second = ctrl.confirm();
    const reqs = http.match(CAP('AADHAAR_ID', 'FRONT'));
    expect(reqs.length).toBe(1);
    reqs[0].flush({ session: session(), requirements: overview() });
    await Promise.all([first, second]);
  });

  it('lets the applicant choose an alternative the server allows and uploads to that choice', async () => {
    const alt = overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1)], { alternativeGroup: 'PROOF', isCurrent: true }),
        item('PASSPORT_ID', 2, [side('INFO_PAGE', 1)], { alternativeGroup: 'PROOF' }),
      ],
    });
    await begin(session(), alt);
    ctrl.chooseTarget('PASSPORT_ID', 'INFO_PAGE');
    expect(ctrl.store.captureTarget()!.item.key).toBe('PASSPORT_ID');
    await takePhoto();
    const p = ctrl.confirm();
    http.expectOne(CAP('PASSPORT_ID', 'INFO_PAGE')).flush({ session: session(), requirements: alt });
    await p;
    expect(ctrl.store.selected()).toBeNull(); // the choice is cleared; the server's view decides again
  });

  it('does not offer a side the server marked not capturable, even if chosen', async () => {
    await begin();
    ctrl.chooseTarget('PAN_ID', 'FRONT'); // PAN is out of order according to the server
    expect(ctrl.store.captureTarget()).toBeNull();
  });

  it('resumes from the server after a refresh (overview read, progress kept)', async () => {
    await begin();
    ctrl.ngOnDestroy();
    // A brand-new store instance (as after a page reload) reads the same state from the server.
    const fresh = TestBed.inject(KycJourneyController);
    expect(fresh).toBe(ctrl); // same injector; the store below proves the read path
    const store = ctrl.store;
    store.requirements.set(null);
    const p = store.loadRequirements();
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(overview({ percentComplete: 50 }));
    await p;
    expect(store.requirements()?.percentComplete).toBe(50);
  });

  /** Mandatory PAN complete; Voter ID optional and still open (what the server returns after the mandatory ones are done). */
  function optionalOpen(patch: Partial<RequirementItem> = {}): RequirementsOverview {
    return overview({
      satisfied: true, percentComplete: 100,
      next: { requirementKey: 'VOTER_ID', requirementName: 'Voter ID', sideKey: 'FRONT', sideLabel: 'Front', isRecapture: false, isOptional: true },
      requirements: [
        item('PAN_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', attemptsUsed: 1, remainingAttempts: 1, canCapture: false })], { state: 'COMPLETE' }),
        item('VOTER_ID', 2, [side('FRONT', 1)], { isRequired: false, isCurrent: true, canSkip: true, ...patch }),
      ],
    });
  }
  const SKIP = `${REQ_URL}/VOTER_ID/skip`;

  it('keeps the station open and follows an optional requirement after the mandatory ones are complete', async () => {
    await begin(session(), optionalOpen());
    expect(ctrl.state()).toBe('DOCUMENT_FRONT_CAPTURE');
    const target = ctrl.store.captureTarget()!;
    expect([target.item.key, target.side.sideKey]).toEqual(['VOTER_ID', 'FRONT']);
    expect(ctrl.store.requirements()!.next!.isOptional).toBe(true);
  });

  it('applies the server answer to a skip and does not mark anything locally before it arrives', async () => {
    await begin(session(), optionalOpen());
    const p = ctrl.skipRequirement('VOTER_ID');
    expect(ctrl.store.requirements()!.requirements[1].state).toBe('NOT_STARTED'); // still not skipped while in flight
    http.expectOne({ method: 'POST', url: SKIP }).flush({
      session: session({ currentStation: 'DOCUMENT_VERIFICATION', processingPending: true } as Partial<SessionState>),
      requirements: overview({
        satisfied: true, captureOpen: false, next: null,
        requirements: [
          item('PAN_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', attemptsUsed: 1, canCapture: false })], { state: 'COMPLETE' }),
          item('VOTER_ID', 2, [side('FRONT', 1, { status: 'SKIPPED', canCapture: false })], { isRequired: false, state: 'SKIPPED' }),
        ],
      }),
    });
    await tick();
    http.match((r) => r.url.endsWith('/process') || r.url.includes('/processing')).forEach((r) => r.flush({}, { status: 500, statusText: 'x' }));
    await p.catch(() => undefined);
    expect(ctrl.store.requirements()!.requirements[1].state).toBe('SKIPPED');
    expect(ctrl.store.requirements()!.requirements[1].state).not.toBe('COMPLETE');
  });

  it('shows the server message when a skip is refused and re-reads the overview', async () => {
    await begin(session(), optionalOpen());
    const p = ctrl.skipRequirement('VOTER_ID');
    http.expectOne({ method: 'POST', url: SKIP }).flush(
      { code: 'MANDATORY_CANNOT_BE_SKIPPED', title: 'A mandatory document cannot be skipped.' }, { status: 409, statusText: 'Conflict' });
    await tick();
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(optionalOpen());
    expect(await p).toBe(false);
    expect(ctrl.notice()).toContain('cannot be skipped');
    expect(ctrl.store.requirements()!.requirements[1].state).toBe('NOT_STARTED'); // not skipped locally
    expect(ctrl.state()).toBe('DOCUMENT_FRONT_CAPTURE');
  });

  it('ignores a second skip while one is in flight (no duplicate request)', async () => {
    await begin(session(), optionalOpen());
    const first = ctrl.skipRequirement('VOTER_ID');
    const second = await ctrl.skipRequirement('VOTER_ID');
    expect(second).toBe(false);
    const reqs = http.match({ method: 'POST', url: SKIP });
    expect(reqs.length).toBe(1);
    reqs[0].flush({ session: session(), requirements: optionalOpen({ state: 'SKIPPED', canSkip: false }) });
    await first;
  });

  it('keeps the other alternative selectable after a failed attempt on the first', async () => {
    const alt = overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1)], { alternativeGroup: 'PROOF', isCurrent: true }),
        item('PASSPORT_ID', 2, [side('INFO_PAGE', 1)], { alternativeGroup: 'PROOF' }),
      ],
    });
    await begin(session(), alt);
    ctrl.chooseTarget('AADHAAR_ID', 'FRONT'); // nothing is captured until one of the alternatives is chosen
    await takePhoto();
    const p = ctrl.confirm();
    http.expectOne(CAP('AADHAAR_ID', 'FRONT')).flush({ code: 'BAD_IMAGE', title: 'Image rejected' }, { status: 400, statusText: 'Bad Request' });
    await p.catch(() => undefined);
    ctrl.chooseTarget('PASSPORT_ID', 'INFO_PAGE');
    expect(ctrl.store.captureTarget()!.item.key).toBe('PASSPORT_ID');
  });

  it('removes an alternative only once the server confirms the other completed', async () => {
    const alt = overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1)], { alternativeGroup: 'PROOF', isCurrent: true }),
        item('PASSPORT_ID', 2, [side('INFO_PAGE', 1)], { alternativeGroup: 'PROOF' }),
      ],
    });
    await begin(session(), alt);
    expect(ctrl.store.requirements()!.requirements[0].state).toBe('NOT_STARTED');
    ctrl.chooseTarget('PASSPORT_ID', 'INFO_PAGE');
    expect(ctrl.store.requirements()!.requirements[0].state).toBe('NOT_STARTED'); // choosing never closes the other
    await takePhoto();
    const p = ctrl.confirm();
    http.expectOne(CAP('PASSPORT_ID', 'INFO_PAGE')).flush({
      session: session(),
      requirements: overview({
        requirements: [
          item('AADHAAR_ID', 1, [side('FRONT', 1, { canCapture: false })], { alternativeGroup: 'PROOF', state: 'NOT_NEEDED' }),
          item('PASSPORT_ID', 2, [side('INFO_PAGE', 1, { status: 'CAPTURED', canCapture: false })], { alternativeGroup: 'PROOF', state: 'COMPLETE' }),
        ],
      }),
    });
    await p;
    expect(ctrl.store.requirements()!.requirements[0].state).toBe('NOT_NEEDED');
  });

  it('resumes after a refresh with a skipped optional taken from the server', async () => {
    await begin();
    const store = ctrl.store;
    store.requirements.set(null);
    const p = store.loadRequirements();
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(optionalOpen({ state: 'SKIPPED', canSkip: false }));
    await p;
    expect(store.requirements()!.requirements[1].state).toBe('SKIPPED');
  });

  it('restores accurate per-requirement processing progress after a refresh (taken from the server, not local state)', async () => {
    await begin();
    const store = ctrl.store;
    store.requirements.set(null);
    const p = store.loadRequirements();
    http.expectOne({ method: 'GET', url: REQ_URL }).flush(overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', canCapture: false })], { state: 'COMPLETE', processingStatus: 'MANUAL_REVIEW' }),
        item('PAN_ID', 2, [side('FRONT', 1, { status: 'NEEDS_RECAPTURE' })], { state: 'NEEDS_RECAPTURE', processingStatus: 'RECAPTURE_REQUIRED' }),
      ],
    }));
    await p;
    expect(store.requirements()!.requirements.map((r) => r.processingStatus)).toEqual(['MANUAL_REVIEW', 'RECAPTURE_REQUIRED']);
  });

  it('goes straight on when the server needs no back after the front (a PAN card)', async () => {
    const p = ctrl.startCapture();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' })
      .flush({ session: session({ usesRequirements: false, expectedCapture: 'DOCUMENT_FRONT' }), accessToken: 'tok' });
    await p;
    await tick();
    ctrl.ready();
    await takePhoto();
    const confirmed = ctrl.confirm();
    http.expectOne(`/api/kyc/sessions/${ID}/capture`)
      .flush(session({ usesRequirements: false, currentStation: 'SELFIE_CAPTURE', expectedCapture: 'SELFIE' }));
    await confirmed;
    expect(ctrl.state()).toBe('SELFIE_PREPARATION');
  });

  /** Any one of three documents (owner decision D21), as the server returns it before anything is captured. */
  function oneOfThree(): RequirementsOverview {
    const alt = { alternativeGroup: 'IDENTITY' };
    return overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1), side('BACK', 2, { canCapture: false })], alt),
        item('PAN_ID', 2, [side('FRONT', 1)], alt),
        item('PASSPORT_ID', 3, [side('INFO_PAGE', 1), side('ADDRESS_PAGE', 2, { canCapture: false })], alt),
      ],
    });
  }

  it('takes no picture until the applicant has chosen one of the alternative documents', async () => {
    await begin(session(), oneOfThree());
    expect(ctrl.store.documentChoices().map((c) => c.key)).toEqual(['AADHAAR_ID', 'PAN_ID', 'PASSPORT_ID']);
    expect(ctrl.store.captureTarget()).toBeNull();
    expect(ctrl.guidance().headline).toBe('Choose your identity document');

    const f = TestBed.createComponent(RequirementChecklistComponent);
    f.detectChanges();
    const root = f.nativeElement as HTMLElement;
    expect(root.querySelectorAll('[data-testid^="choose-document-"]').length).toBe(3);
    expect(root.querySelector('[data-testid="requirement-next"]')).toBeNull();
    (root.querySelector('[data-testid="choose-document-PASSPORT_ID"]') as HTMLButtonElement).click();
    f.detectChanges();
    expect(root.querySelector('[data-testid="document-choice"]')).toBeNull();
    expect(root.querySelector('[data-testid="requirement-next"]')!.textContent).toContain('Passport, Photo page'); // not the list order
    expect(ctrl.store.documentChoices()).toEqual([]);
    const target = ctrl.store.captureTarget()!;
    expect([target.item.key, target.side.sideKey]).toEqual(['PASSPORT_ID', 'INFO_PAGE']);
  });

  it('offers no choice once a document is under way, or when both documents are required', async () => {
    const started = oneOfThree();
    started.requirements[1] = { ...started.requirements[1], state: 'IN_PROGRESS' };
    await begin(session(), started);
    expect(ctrl.store.documentChoices()).toEqual([]);
    ctrl.store.requirements.set(overview()); // no alternative group: every document is asked for
    expect(ctrl.store.documentChoices()).toEqual([]);
    expect(ctrl.store.captureTarget()).not.toBeNull();
  });

  it('keeps the legacy front/back flow for sessions without requirements', async () => {
    const legacy = session({ usesRequirements: false, expectedCapture: 'DOCUMENT_FRONT' });
    const p = ctrl.startCapture();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' }).flush({ session: legacy, accessToken: 'tok' });
    await p;
    await tick();
    http.expectNone(REQ_URL);
    expect(ctrl.store.usesRequirements()).toBe(false);
    ctrl.ready();
    await ctrl.capture();
    const c = ctrl.confirm();
    const req = http.expectOne(`/api/kyc/sessions/${ID}/capture`);
    expect((req.request.body as FormData).get('captureType')).toBe('DOCUMENT_FRONT');
    req.flush(session({ usesRequirements: false, expectedCapture: 'DOCUMENT_BACK' }));
    await c;
  });
});

describe('deriveSyncEvent for requirement sessions', () => {
  const base = { status: 'IN_PROGRESS', isTerminal: false, currentStation: 'DOCUMENT_CAPTURE', expectedCapture: null, processingPending: false, statusMessage: null };

  it('asks for document capture from the station, not from an evidence type', () => {
    expect(deriveSyncEvent({ ...base, usesRequirements: true }, false)).toEqual({ type: 'BEGIN_DOCUMENT' });
  });
  it('is unchanged for legacy sessions', () => {
    expect(deriveSyncEvent({ ...base }, false)).toBeNull();
    expect(deriveSyncEvent({ ...base, expectedCapture: 'DOCUMENT_BACK' }, false)).toEqual({ type: 'EXPECT_BACK' });
  });
  it('does not claim a capture once the station moved on', () => {
    expect(deriveSyncEvent({ ...base, usesRequirements: true, currentStation: 'SELFIE_CAPTURE', expectedCapture: 'SELFIE' }, false)).toEqual({ type: 'BEGIN_SELFIE' });
  });
});

describe('RequirementChecklistComponent', () => {
  let ctrl: KycJourneyController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(withInterceptors([errorInterceptor, sessionTokenInterceptor])),
        provideHttpClientTesting(),
        KycJourneyController,
        { provide: CameraService, useValue: fakeCamera() },
      ],
    });
    ctrl = TestBed.inject(KycJourneyController);
  });
  afterEach(() => ctrl.ngOnDestroy());

  async function render(ov: RequirementsOverview, patch: Partial<SessionState> = {}): Promise<HTMLElement> {
    ctrl.store.session.set(session(patch));
    ctrl.store.requirements.set(ov);
    const fixture = TestBed.createComponent(RequirementChecklistComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }
  const q = (el: HTMLElement, id: string) => el.querySelector(`[data-testid="${id}"]`);

  it('lists the documents in the server order with their sides and the next action', async () => {
    const el = await render(overview());
    const names = Array.from(el.querySelectorAll('.item .name')).map((n) => n.textContent!.trim());
    expect(names).toEqual(['Aadhaar card', 'PAN card']);
    expect(q(el, 'side-AADHAAR_ID-FRONT')).not.toBeNull();
    expect(q(el, 'side-AADHAAR_ID-BACK')).not.toBeNull();
    expect(q(el, 'requirement-next')!.textContent).toContain('Aadhaar card');
    expect(q(el, 'current-target')).not.toBeNull();
  });

  it('shows progress, completed documents and remaining attempts', async () => {
    const el = await render(overview({
      percentComplete: 67,
      next: { requirementKey: 'PAN_ID', requirementName: 'PAN card', sideKey: 'FRONT', sideLabel: 'Front', isRecapture: false, isOptional: false },
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', attemptsUsed: 1, remainingAttempts: 1, isRecapture: true }), side('BACK', 2, { status: 'CAPTURED', attemptsUsed: 1, remainingAttempts: 1, isRecapture: true })], { state: 'COMPLETE' }),
        item('PAN_ID', 2, [side('FRONT', 1)], { isCurrent: true }),
      ],
    }));
    expect(q(el, 'requirement-percent')!.textContent).toContain('67%');
    expect(q(el, 'req-state-AADHAAR_ID')!.textContent).toContain('Done');
    expect(q(el, 'attempts-AADHAAR_ID-FRONT')!.textContent).toContain('1 of 2 attempts left');
    expect(q(el, 'choose-AADHAAR_ID-FRONT')!.textContent).toContain('Retake'); // recapture available
  });

  it('shows alternatives and hides the one the server made unnecessary', async () => {
    const el = await render(overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1)], { alternativeGroup: 'PROOF', isCurrent: true }),
        item('PASSPORT_ID', 2, [side('INFO_PAGE', 1)], { alternativeGroup: 'PROOF' }),
      ],
    }));
    expect(el.querySelectorAll('[data-testid="alternative-note"]').length).toBe(2);
    expect(q(el, 'choose-PASSPORT_ID-INFO_PAGE')!.textContent).toContain('Use this document');

    const done = await render(overview({
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1, { canCapture: false, refusalCode: 'ALTERNATIVE_ALREADY_CHOSEN' })], { alternativeGroup: 'PROOF', state: 'NOT_NEEDED' }),
        item('PASSPORT_ID', 2, [side('INFO_PAGE', 1, { status: 'CAPTURED', attemptsUsed: 1 })], { alternativeGroup: 'PROOF', state: 'COMPLETE' }),
      ],
    }));
    expect(q(done, 'req-state-AADHAAR_ID')!.textContent).toContain('Not needed');
    expect(q(done, 'choose-AADHAAR_ID-FRONT')).toBeNull(); // cannot be started
  });

  it('says so when attempts are exhausted and offers no retake', async () => {
    const el = await render(overview({
      requirements: [item('PAN_ID', 1, [side('FRONT', 1, { status: 'NEEDS_RECAPTURE', attemptsUsed: 2, remainingAttempts: 0, canCapture: false, isRecapture: true })], { state: 'FAILED' })],
      next: null,
    }));
    expect(q(el, 'exhausted-PAN_ID-FRONT')!.textContent).toContain('No attempts left');
    expect(q(el, 'choose-PAN_ID-FRONT')).toBeNull();
  });

  it('shows an outstanding optional document with a skip control only when the server allows it', async () => {
    const ov = overview({
      satisfied: true, percentComplete: 100,
      next: { requirementKey: 'VOTER_ID', requirementName: 'Voter ID', sideKey: 'FRONT', sideLabel: 'Front', isRecapture: false, isOptional: true },
      requirements: [
        item('PAN_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', canCapture: false })], { state: 'COMPLETE' }),
        item('VOTER_ID', 2, [side('FRONT', 1)], { isRequired: false, isCurrent: true, canSkip: true }),
      ],
    });
    const el = await render(ov);
    expect(q(el, 'req-VOTER_ID')!.textContent).toContain('Optional');
    expect(q(el, 'requirement-next')!.textContent).toContain('optional');
    expect(q(el, 'skip-VOTER_ID')).not.toBeNull();
    expect(q(el, 'skip-PAN_ID')).toBeNull(); // mandatory: no control
    expect(q(el, 'req-state-VOTER_ID')!.textContent).not.toContain('Done');
  });

  it('asks for confirmation before skipping, and cancelling sends nothing', async () => {
    ctrl.store.session.set(session());
    ctrl.store.requirements.set(overview({
      requirements: [item('VOTER_ID', 1, [side('FRONT', 1)], { isRequired: false, canSkip: true })], next: null,
    }));
    const fixture = TestBed.createComponent(RequirementChecklistComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    const spy = vi.spyOn(ctrl, 'skipRequirement').mockResolvedValue(true);
    (q(el, 'skip-VOTER_ID') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(spy).not.toHaveBeenCalled();
    expect(q(el, 'skip-confirm-VOTER_ID')).not.toBeNull();
    (q(el, 'skip-no-VOTER_ID') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(spy).not.toHaveBeenCalled();
    (q(el, 'skip-VOTER_ID') as HTMLButtonElement).click();
    fixture.detectChanges();
    (q(el, 'skip-yes-VOTER_ID') as HTMLButtonElement).click();
    await fixture.whenStable();
    expect(spy).toHaveBeenCalledWith('VOTER_ID');
  });

  it('labels a skipped document as skipped and never as done', async () => {
    const el = await render(overview({
      requirements: [item('VOTER_ID', 1, [side('FRONT', 1, { status: 'SKIPPED', canCapture: false })], { isRequired: false, state: 'SKIPPED' })], next: null,
    }));
    expect(q(el, 'req-state-VOTER_ID')!.textContent).toContain('Skipped');
    expect(q(el, 'skipped-note')).not.toBeNull();
    expect(q(el, 'skip-VOTER_ID')).toBeNull();
    expect(q(el, 'choose-VOTER_ID-FRONT')).toBeNull();
  });

  it('shows each requirement has its own processing state independently, in wording that does not claim verification', async () => {
    const el = await render(overview({
      next: null,
      requirements: [
        item('AADHAAR_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', canCapture: false })], { state: 'COMPLETE', processingStatus: 'VALIDATED' }),
        item('PAN_ID', 2, [side('FRONT', 1, { status: 'CAPTURED', canCapture: false })], { state: 'COMPLETE', processingStatus: 'MANUAL_REVIEW' }),
        item('PASSPORT_ID', 3, [side('INFO_PAGE', 1, { status: 'NEEDS_RECAPTURE' })], { state: 'NEEDS_RECAPTURE', processingStatus: 'RECAPTURE_REQUIRED', processingReasons: ['DOCUMENT_TYPE_MISMATCH'] }),
      ],
    }));
    expect(q(el, 'processing-AADHAAR_ID')!.textContent).toContain('Document details extracted');
    expect(q(el, 'processing-PAN_ID')!.textContent).toContain('Awaiting manual review');
    expect(q(el, 'processing-PASSPORT_ID')!.textContent).toContain('Recapture required');
    expect(q(el, 'processing-PASSPORT_ID')!.textContent).toContain('not the requested document');
    expect(el.textContent!.toLowerCase()).not.toContain('verified');
    expect(q(el, 'processing-summary')!.textContent).toContain('captured again'); // recapture takes precedence in the one-line summary
  });

  it('shows no processing line for a skipped or not-needed requirement and never a success summary', async () => {
    const el = await render(overview({
      next: null,
      requirements: [
        item('VOTER_ID', 1, [side('FRONT', 1, { status: 'SKIPPED', canCapture: false })], { isRequired: false, state: 'SKIPPED', processingStatus: 'SKIPPED' }),
        item('AADHAAR_ID', 2, [side('FRONT', 1, { canCapture: false })], { alternativeGroup: 'PROOF', state: 'NOT_NEEDED', processingStatus: 'NOT_NEEDED' }),
      ],
    }));
    expect(q(el, 'processing-VOTER_ID')).toBeNull();
    expect(q(el, 'processing-AADHAAR_ID')).toBeNull();
    expect(q(el, 'processing-summary')).toBeNull();
    expect(q(el, 'req-state-VOTER_ID')!.textContent).toContain('Skipped');
  });

  it('says documents are being checked while any requirement is processing', async () => {
    const el = await render(overview({
      next: null,
      requirements: [item('PAN_ID', 1, [side('FRONT', 1, { status: 'CAPTURED', canCapture: false })], { state: 'COMPLETE', processingStatus: 'PROCESSING' })],
    }));
    expect(q(el, 'processing-PAN_ID')!.textContent).toContain('Extracting document details');
    expect(q(el, 'processing-summary')!.textContent).toContain('Checking your documents');
  });

  it('renders nothing for a legacy session', async () => {
    const el = await render(overview(), { usesRequirements: false });
    expect(q(el, 'requirement-checklist')).toBeNull();
  });
});
