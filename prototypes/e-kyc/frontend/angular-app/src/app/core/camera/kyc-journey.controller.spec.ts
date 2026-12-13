import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { computed, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { errorInterceptor, sessionTokenInterceptor } from '../interceptors/interceptors';
import { SessionState, STATION_ORDER, StationState } from '../models/api.models';
import { CameraService } from './camera.service';
import { KycJourneyController } from './kyc-journey.controller';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const STATUS_URL = `/api/kyc/sessions/${ID}/status`;

function session(patch: Partial<SessionState> = {}): SessionState {
  return {
    id: ID, reference: 'KYC-WATCH', status: 'IN_PROGRESS', outcome: 'PENDING', currentStation: 'DOCUMENT_CAPTURE',
    workflowVersionId: 'v', workflowVersion: 1, workflowName: 'Default', progressPercent: 20, isTerminal: false,
    manualReviewRequired: false, expectedCapture: 'DOCUMENT_FRONT', processingPending: false, stationDeadline: null,
    statusMessage: null, documentType: null, createdAt: '', serverTime: '', isDemo: true, reviewStatus: 'NOT_REQUIRED',
    stations: STATION_ORDER.map((key, i) => ({
      key, sequence: i + 1, title: key, instructions: '', isEnabled: true, status: 'PENDING', captureType: 'NONE',
      requireBackSide: true, ocrEnabled: true, faceMatchEnabled: true, livenessEnabled: true, retriesUsed: 0, maxRetries: 2,
      timeoutSeconds: 0, startedAt: null, completedAt: null, message: null,
    }) as StationState),
    ...patch,
  } as SessionState;
}

/** Camera double: always grants access; records start/stop so stream cleanup can be asserted. */
function fakeCamera() {
  const status = signal<string>('idle');
  return {
    status,
    error: signal<string | null>(null),
    stream: signal(null),
    devices: signal([{ deviceId: 'cam-1', label: 'Test camera' }]),
    activeDeviceId: signal('cam-1'),
    facingMode: signal('environment'),
    resolution: signal({ width: 1280, height: 720 }),
    isActive: computed(() => status() === 'active'),
    supportsDeviceSelection: computed(() => false),
    start: vi.fn(async () => { status.set('active'); return true; }),
    stop: vi.fn(() => status.set('idle')),
    switchFacingMode: vi.fn(async () => true), deviceChanges: signal(0), sampleFrame: vi.fn((): unknown => null),
    switchDevice: vi.fn(async () => true),
    captureFrame: vi.fn(),
  };
}

const tick = () => new Promise<void>((r) => setTimeout(r, 0));

describe('KycJourneyController: backend session watcher', () => {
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
  });

  afterEach(() => {
    ctrl.ngOnDestroy();
    // Phase 3: entering the selfie station asks the backend whether liveness is enabled (it is not, by default).
    http.match((r) => r.url.endsWith('/liveness/status')).forEach((r) => r.flush({ enabled: false, state: 'DISABLED' }));
    // Entering the selfie station also lets the server prepare the document portraits (fire and forget).
    http.match((r) => r.url.endsWith('/face-match/prepare')).forEach((r) => r.flush(null, { status: 204, statusText: 'No Content' }));
    http.verify();
  });

  /** Starts a journey whose create response is `state`; answers the result/events reads of a finished journey. */
  async function begin(state: SessionState): Promise<void> {
    const p = ctrl.startCapture();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' }).flush({ session: state, accessToken: 'tok' });
    await p;
    await tick();
    answerResultReads();
  }

  function answerResultReads(outcome = 'MANUAL_REVIEW'): void {
    http.match((r) => r.url.endsWith('/result')).forEach((r) => r.flush({ outcome, reviewStatus: 'PENDING' }));
    http.match((r) => r.url.endsWith('/events')).forEach((r) => r.flush([]));
  }

  it('moves an idle session that the backend expired to the finished screen and releases the camera', async () => {
    await begin(session());
    expect(ctrl.state()).not.toBe('COMPLETED');
    expect(camera.isActive()).toBe(true);

    const w = ctrl.watch();
    http.expectOne(STATUS_URL).flush(session({ status: 'EXPIRED', outcome: 'EXPIRED', isTerminal: true, expectedCapture: null }));
    await w;
    await tick();
    answerResultReads('EXPIRED');

    expect(ctrl.state()).toBe('COMPLETED');
    expect(ctrl.store.session()?.status).toBe('EXPIRED');
    expect(camera.stop).toHaveBeenCalled();
    expect(camera.isActive()).toBe(false);
  });

  it('shows the reviewer’s request for information and restarts the camera for the requested capture', async () => {
    await begin(session({ status: 'MANUAL_REVIEW', outcome: 'MANUAL_REVIEW', isTerminal: true, expectedCapture: null, reviewStatus: 'PENDING' }));
    expect(ctrl.state()).toBe('COMPLETED');
    expect(camera.start).toHaveBeenCalledTimes(1);

    const w = ctrl.watch();
    http.expectOne(STATUS_URL).flush(session({
      status: 'IN_PROGRESS', currentStation: 'SELFIE_CAPTURE', expectedCapture: 'SELFIE', reviewStatus: 'INFO_REQUESTED',
      statusMessage: 'Please retake your selfie in better light',
    }));
    await w;
    expect(ctrl.infoRequest()).toBe('Please retake your selfie in better light');
    expect(ctrl.state()).toBe('COMPLETED'); // the veil waits for the applicant to click Continue
    expect(ctrl.store.result()).toBeNull(); // the stale result is hidden

    await ctrl.continueAfterInfoRequest();
    expect(ctrl.infoRequest()).toBeNull();
    expect(camera.start).toHaveBeenCalledTimes(2);
    expect(ctrl.state()).not.toBe('COMPLETED');
    expect(ctrl.store.result()).toBeNull();
  });

  it('reloads the result when a reviewer decides', async () => {
    await begin(session({ status: 'MANUAL_REVIEW', outcome: 'MANUAL_REVIEW', isTerminal: true, expectedCapture: null, reviewStatus: 'PENDING' }));

    const w = ctrl.watch();
    http.expectOne(STATUS_URL).flush(session({ status: 'COMPLETED', outcome: 'REVIEW_APPROVED', isTerminal: true, expectedCapture: null, reviewStatus: 'APPROVED' }));
    await tick();
    http.expectOne((r) => r.url.endsWith('/result')).flush({ outcome: 'REVIEW_APPROVED', reviewStatus: 'APPROVED' });
    await w;
    http.expectOne((r) => r.url.endsWith('/events')).flush([]);
    expect(ctrl.store.result()?.outcome).toBe('REVIEW_APPROVED');
  });

  it('stops polling once a session is final and not awaiting review', async () => {
    await begin(session({ status: 'COMPLETED', outcome: 'DEMO_PASSED' as SessionState['outcome'], isTerminal: true, expectedCapture: null }));
    await ctrl.watch();
    http.expectNone(STATUS_URL);
  });

  it('turns a camera failure during capture into a recoverable error instead of a dead shutter', async () => {
    await begin(session());
    const capturing = ctrl.state();
    expect(capturing).not.toBe('ERROR');

    // e.g. the browser ended the track or the webcam was unplugged
    camera.status.set('error');
    camera.error.set('The camera was disconnected or stopped.');
    TestBed.tick();
    expect(ctrl.state()).toBe('ERROR');
    expect(ctrl.context().lastError).toContain('disconnected');

    await ctrl.retry(); // "Try again"
    expect(camera.start).toHaveBeenCalledTimes(2);
    expect(ctrl.state()).toBe(capturing);
  });

  it('catches a camera that failed during preview when the next capture needs it', async () => {
    await begin(session());
    if (!ctrl.isCapturing()) ctrl.ready(); // skip the preparation countdown
    ctrl.setVideoElement(document.createElement('video'));
    camera.captureFrame.mockResolvedValue({ blob: new Blob(['x']), dataUrl: 'data:,', width: 1280, height: 720 });
    await ctrl.capture(); // -> preview (camera not needed)
    expect(ctrl.isPreviewing()).toBe(true);
    camera.status.set('error');
    TestBed.tick();
    expect(ctrl.isPreviewing()).toBe(true); // a preview is not interrupted

    ctrl.retake(); // back to capture: now the dead camera must surface
    TestBed.tick();
    expect(ctrl.state()).toBe('ERROR');
  });

  it('ignores camera status changes once the camera is no longer needed', async () => {
    await begin(session({ status: 'COMPLETED', outcome: 'DEMO_PASSED' as SessionState['outcome'], isTerminal: true, expectedCapture: null }));
    camera.status.set('error');
    TestBed.tick();
    expect(ctrl.state()).toBe('COMPLETED');
  });

  it('clears its polling interval on destroy', () => {
    const spy = vi.spyOn(globalThis, 'clearInterval');
    ctrl.ngOnDestroy();
    expect(spy).toHaveBeenCalled();
  });
});

describe('KycJourneyController: automated liveness', () => {
  let http: HttpTestingController;
  let ctrl: KycJourneyController;
  let camera: ReturnType<typeof fakeCamera>;
  const BASE = `/api/kyc/sessions/${ID}`;
  const selfie = () => session({ currentStation: 'SELFIE_CAPTURE', expectedCapture: 'SELFIE' });
  const view = (patch: object = {}) => ({
    challengeId: 'c1', attemptNumber: 1, maxAttempts: 3, state: 'CHALLENGE_PENDING', instruction: 'Look directly at the camera.', hint: null,
    action: null, completedActions: 0, totalActions: 3, captured: false, canRetry: false, padStatus: null, outcome: null, message: null,
    nextSequence: 1, expiresAt: '2030-01-01T00:00:00Z', contractVersion: 'liveness-stream/1.0', ...patch,
  });
  const wait = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));

  async function next(url: string) {
    for (let i = 0; i < 100; i++) {
      TestBed.tick();
      const found = http.match(url);
      if (found.length) return found[0];
      await wait(10);
    }
    throw new Error(`No request to ${url}`);
  }

  beforeEach(async () => {
    sessionStorage.clear();
    camera = fakeCamera();
    camera.captureFrame.mockResolvedValue({ blob: new Blob(['frame']), dataUrl: '', width: 960, height: 540 });
    TestBed.configureTestingModule({
      providers: [provideRouter([]), KycJourneyController, { provide: CameraService, useValue: camera },
        provideHttpClient(withInterceptors([errorInterceptor, sessionTokenInterceptor])), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    ctrl = TestBed.inject(KycJourneyController);
    ctrl.setVideoElement({} as HTMLVideoElement);
    const p = ctrl.startCapture();
    http.expectOne({ method: 'POST', url: '/api/kyc/sessions' }).flush({ session: selfie(), accessToken: 'tok' });
    await p;
    (await next(`${BASE}/liveness/status`)).flush({ enabled: true, state: 'NOT_STARTED', reasonCodes: [] });
    await wait(10);
    if (!ctrl.isCapturing()) ctrl.ready();
  });

  afterEach(() => ctrl.ngOnDestroy());

  it('asks the server to prepare the document portraits when the selfie step opens, and a failure changes nothing', async () => {
    const prepare = await next(`${BASE}/face-match/prepare`);
    expect(prepare.request.method).toBe('POST');
    expect(prepare.request.body).toBeNull();
    prepare.flush({}, { status: 503, statusText: 'x' });
    await wait(10);
    expect(ctrl.state()).toBe('SELFIE_CAPTURE');
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view(), session: null });
  });

  it('starts by itself, sends frames one at a time and needs no shutter or submit', async () => {
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view(), session: null });
    const first = await next(`${BASE}/liveness/stream/c1/frames`);
    expect((first.request.body as FormData).get('sequence')).toBe('1');

    await ctrl.capture(); // the old shutter path does nothing
    http.expectNone(`${BASE}/capture`);
    first.flush({ liveness: view({ instruction: 'Slowly turn your head left.' }), session: null });
    const second = await next(`${BASE}/liveness/stream/c1/frames`);
    expect((second.request.body as FormData).get('sequence')).toBe('2');
    expect(ctrl.livenessView()?.instruction).toBe('Slowly turn your head left.');

    second.flush({
      liveness: view({ captured: true, outcome: 'INCONCLUSIVE' }),
      session: session({ currentStation: 'VERIFICATION_RESULT', status: 'MANUAL_REVIEW', expectedCapture: null }),
    });
    await wait(200);
    http.expectNone(`${BASE}/liveness/stream/c1/frames`);
    http.expectNone(`${BASE}/capture`);
    expect(ctrl.state()).not.toBe('SELFIE_CAPTURE');
    for (let i = 0; i < 300 && ctrl.livenessRunning(); i++) await wait(10);
    expect(ctrl.livenessRunning()).toBe(false);
  });

  it('after a failed attempt waits for the applicant instead of restarting', async () => {
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view(), session: null });
    (await next(`${BASE}/liveness/stream/c1/frames`)).flush({
      liveness: view({ state: 'CHALLENGE_FAILED', outcome: 'RETRY_REQUIRED', canRetry: true, message: 'Try again, please.' }), session: selfie(),
    });
    await wait(200);
    TestBed.tick();
    http.expectNone(`${BASE}/liveness/stream`);
    expect(ctrl.livenessPrompt()).toEqual({ message: 'Try again, please.', canRetry: true });

    ctrl.retryLiveness();
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view({ attemptNumber: 2 }), session: null });
  });

  it('stops the loop and offers a person when no attempts remain', async () => {
    (await next(`${BASE}/liveness/stream`)).flush(
      { title: 'No liveness attempts remain.', code: 'LIVENESS_ATTEMPTS_EXHAUSTED' }, { status: 409, statusText: 'Conflict' });
    await wait(200);
    TestBed.tick();
    http.expectNone(`${BASE}/liveness/stream`);
    expect(ctrl.livenessPrompt()?.canRetry).toBe(false);

    const p = ctrl.requestAssistedReview();
    (await next(`${BASE}/liveness/assist`)).flush({
      liveness: view({ captured: true, outcome: 'INCONCLUSIVE', message: 'A reviewer will look at this session.' }),
      session: session({ currentStation: 'VERIFICATION_RESULT', status: 'MANUAL_REVIEW', expectedCapture: null }),
    });
    await p;
    // Kept for the screen reader: the selfie step itself is gone by now.
    expect(ctrl.livenessOutcome()).toBe('A reviewer will look at this session.');
  });

  it('stops sending frames once the journey is left', async () => {
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view(), session: null });
    const frame = await next(`${BASE}/liveness/stream/c1/frames`);
    ctrl.newSession();
    frame.flush({ liveness: view(), session: null });
    await wait(300);
    http.expectNone(`${BASE}/liveness/stream/c1/frames`);
  });

  it('keeps going after a brief server error, without treating it as a result', async () => {
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view(), session: null });
    (await next(`${BASE}/liveness/stream/c1/frames`)).flush({ title: 'busy' }, { status: 503, statusText: 'Unavailable' });
    const again = await next(`${BASE}/liveness/stream/c1/frames`);
    expect((again.request.body as FormData).get('sequence')).toBe('2');
    expect(ctrl.livenessPrompt()).toBeNull();
    expect(ctrl.state()).toBe('SELFIE_CAPTURE');
  });

  it('pauses while the camera is interrupted and resumes the same check when it returns', async () => {
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view(), session: null });
    const frame = await next(`${BASE}/liveness/stream/c1/frames`);
    camera.status.set('requesting');
    frame.flush({ liveness: view(), session: null });
    for (let i = 0; i < 100 && ctrl.livenessRunning(); i++) await wait(10);
    TestBed.tick();
    http.expectNone(`${BASE}/liveness/stream/c1/frames`);

    camera.status.set('active');
    (await next(`${BASE}/liveness/stream`)).flush({ liveness: view({ nextSequence: 2 }), session: null });
    expect((((await next(`${BASE}/liveness/stream/c1/frames`)).request.body) as FormData).get('sequence')).toBe('2');
  });
});
