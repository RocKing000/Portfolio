import { computed, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ApiError } from '../models/api.models';
import { KycSessionStore } from '../session/kyc-session.store';
import { AUTO_CAPTURE_OPTIONS, AutoCaptureOptions, FrameSample, analyseFrame, difference, localIssue } from './auto-capture';
import { CameraService, CameraStatus } from './camera.service';
import { KycJourneyController } from './kyc-journey.controller';

const W = 160;
const H = 90;

/** Synthetic picture: bright on one side, dark on the other, so two "pages" differ clearly. */
function page(split: 'left' | 'top'): FrameSample {
  const data = new Uint8ClampedArray(W * H);
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) data[y * W + x] = (split === 'left' ? x < W / 2 : y < H / 2) ? 60 : 200;
  return { data, width: W, height: H };
}
const flat = (v: number): FrameSample => ({ data: new Uint8ClampedArray(W * H).fill(v), width: W, height: H });

describe('frame sampling', () => {
  it('rejects dark, blank, glaring and moving pictures before any server call', () => {
    const still = analyseFrame(page('left'));
    expect(localIssue(analyseFrame(flat(5)), still)).toBe('TOO_DARK');
    expect(localIssue(analyseFrame(flat(250)), still)).toBe('OVEREXPOSED');
    expect(localIssue(analyseFrame(flat(128)), still)).toBe('NOTHING_IN_VIEW');
    expect(localIssue(still, null)).toBe('MOVING');
    expect(localIssue(still, analyseFrame(page('top')))).toBe('MOVING');
    expect(localIssue(still, still)).toBeNull();
    expect(difference(still.signature, analyseFrame(page('top')).signature)).toBeGreaterThan(10);
  });
});

describe('automatic capture', () => {
  const options: AutoCaptureOptions = { sampleMs: 1, stableSamples: 2, retryMs: 5, unavailableMs: 5, rearmMs: 60_000, timeoutMs: 60_000, manualFallback: false };
  const sides = [
    { sideKey: 'INFO_PAGE', label: 'Photo page', attemptsUsed: 0, canCapture: true },
    { sideKey: 'ADDRESS_PAGE', label: 'Address page', attemptsUsed: 0, canCapture: true },
  ];
  const item = { key: 'PASSPORT_DOC', name: 'Passport', sides };

  let sample: FrameSample | null;
  let sideIndex: ReturnType<typeof signal<number>>;
  let ctrl: KycJourneyController;
  let camera: ReturnType<typeof fakeCamera>;
  let store: ReturnType<typeof fakeStore>;

  function fakeCamera() {
    const status = signal<CameraStatus>('active');
    return {
      status,
      isActive: computed(() => status() === 'active'),
      error: signal<string | null>(null),
      devices: signal([{ deviceId: 'a', label: 'a' }]),
      deviceChanges: signal(0),
      facingMode: signal('environment'),
      resolution: signal(null),
      sampleFrame: vi.fn(() => sample),
      captureFrame: vi.fn(async () => ({ blob: new Blob(['x']), dataUrl: 'data:,', width: W, height: H })),
      switchFacingMode: vi.fn(async () => true),
      start: vi.fn(async () => true),
      stop: vi.fn(),
    };
  }

  function fakeStore(liveness: boolean) {
    sideIndex = signal(0);
    const state = { currentStation: 'DOCUMENT_CAPTURE', isTerminal: false, processingPending: false, expectedCapture: null, status: 'IN_PROGRESS' };
    return {
      session: signal<unknown>(null),
      busy: signal(false),
      retryScheduled: signal(false),
      usesRequirements: () => true,
      captureTarget: computed(() => (sides[sideIndex()] ? { item, side: sides[sideIndex()] } : null)),
      captureCheck: vi.fn(async (_t: unknown, _b: Blob) => ({ ready: true, issues: [] as string[], detectedType: 'PASSPORT' as string | null })),
      captureRequirement: vi.fn(async (_t: unknown, _b: Blob, _m?: string) => {
        sideIndex.update((i) => i + 1);
        return state;
      }),
      capture: vi.fn(async () => state),
      loadRequirements: vi.fn(async () => undefined),
      loadLivenessStatus: vi.fn(async () => ({ enabled: liveness })),
      prepareFaceMatch: vi.fn(async () => undefined),
      refresh: vi.fn(async () => state),
      poll: vi.fn(async () => null),
      loadResult: vi.fn(),
      loadEvents: vi.fn(),
      reset: vi.fn(),
    };
  }

  function setUp(opts: Partial<AutoCaptureOptions> = {}, liveness = false): void {
    sample = page('left');
    camera = fakeCamera();
    store = fakeStore(liveness);
    TestBed.configureTestingModule({
      providers: [
        KycJourneyController,
        { provide: CameraService, useValue: camera },
        { provide: KycSessionStore, useValue: store },
        { provide: AUTO_CAPTURE_OPTIONS, useValue: { ...options, ...opts } },
      ],
    });
    ctrl = TestBed.inject(KycJourneyController);
    ctrl.setVideoElement(document.createElement('video'));
  }

  function toDocumentCapture(): void {
    for (const e of ['SESSION_CREATED', 'PERMISSION_GRANTED', 'BEGIN_DOCUMENT', 'READY'] as const) ctrl.machine.send(e);
  }

  const until = (assertion: () => void) =>
    vi.waitFor(() => {
      TestBed.tick();
      assertion();
    }, { timeout: 2000, interval: 5 });
  const settle = () => new Promise((r) => setTimeout(r, 60));

  afterEach(() => ctrl.ngOnDestroy());

  it('captures a steady page without any click and reports it only after the upload', async () => {
    setUp();
    let release!: () => void;
    store.captureRequirement.mockImplementationOnce(async () => {
      await new Promise<void>((r) => (release = r));
      sideIndex.set(1);
      return { currentStation: 'DOCUMENT_CAPTURE', isTerminal: false, processingPending: false } as never;
    });
    toDocumentCapture();
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
    expect(ctrl.lastCaptured()).toBeNull(); // still saving
    expect(store.captureCheck.mock.calls[0][0]).toEqual({ selfie: false, requirementKey: 'PASSPORT_DOC', sideKey: 'INFO_PAGE' });
    release();
    await until(() => expect(ctrl.lastCaptured()).toBe('Photo page of Passport'));
  });

  it('waits for the page to change, then captures the second page once', async () => {
    setUp();
    toDocumentCapture();
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
    await until(() => expect(ctrl.auto().hint).toContain('Now show Address page'));
    await settle();
    expect(store.captureRequirement).toHaveBeenCalledTimes(1); // the same page is not taken twice
    sample = page('top');
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(2));
    expect(store.captureCheck.mock.calls[1][0]).toEqual({ selfie: false, requirementKey: 'PASSPORT_DOC', sideKey: 'ADDRESS_PAGE' });
    await settle();
    expect(store.captureRequirement).toHaveBeenCalledTimes(2);
  });

  it('asks the server about a similar-looking next page once the short wait is over', async () => {
    setUp({ rearmMs: 100 });
    toDocumentCapture();
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(2));
    expect(store.captureCheck.mock.calls[1][0]).toEqual({ selfie: false, requirementKey: 'PASSPORT_DOC', sideKey: 'ADDRESS_PAGE' });
  });

  it('never sends an unusable picture, and starts by itself when the light improves', async () => {
    setUp();
    sample = flat(5);
    toDocumentCapture();
    await until(() => expect(ctrl.auto().hint).toContain('too dark'));
    await settle();
    expect(store.captureCheck).not.toHaveBeenCalled();
    sample = page('left');
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
  });

  it('shows why the server would not accept a frame and tries again', async () => {
    setUp();
    store.captureCheck.mockResolvedValueOnce({ ready: false, issues: ['CUT_OFF'], detectedType: null });
    toDocumentCapture();
    await until(() => expect(ctrl.auto().phase).toBe('retake'));
    expect(ctrl.auto().hint).toContain('outside the picture');
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
  });

  it('says when the checking service is unavailable and recovers', async () => {
    setUp({ unavailableMs: 80 });
    store.captureCheck.mockRejectedValueOnce(new ApiError(503, 'UNAVAILABLE', 'down'));
    toDocumentCapture();
    await until(() => expect(ctrl.auto().phase).toBe('technical'));
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
  });

  it('does not claim success when the upload fails, and retries', async () => {
    setUp();
    store.captureRequirement.mockRejectedValueOnce(new ApiError(409, 'STALE_CAPTURE', 'changed'));
    toDocumentCapture();
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
    expect(ctrl.lastCaptured()).toBeNull();
    await until(() => expect(ctrl.lastCaptured()).toBe('Photo page of Passport'));
  });

  it('stops after the timeout and resumes when asked', async () => {
    setUp({ timeoutMs: 250 });
    sample = flat(128);
    toDocumentCapture();
    await until(() => expect(ctrl.autoPaused()).toBe(true));
    expect(ctrl.auto().phase).toBe('timeout');
    sample = page('left');
    ctrl.retryAutoCapture();
    await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
  });

  describe('manual shutter fallback', () => {
    const refuse = (issue: string) => store.captureCheck.mockImplementation(async () => ({ ready: false, issues: [issue], detectedType: null }));

    it('is not offered when automatic capture succeeds before the time is up', async () => {
      setUp({ manualFallback: true, timeoutMs: 400 });
      toDocumentCapture();
      await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
      expect(ctrl.manualOffered()).toBe(false);
      await ctrl.captureManually(); // nothing is offered, so nothing happens
      expect(store.captureRequirement).toHaveBeenCalledTimes(1);
      expect(store.captureRequirement.mock.calls[0][2]).toBeUndefined();
    });

    it('is offered after the time is up, keeps looking, and is withdrawn when automatic capture then succeeds', async () => {
      setUp({ manualFallback: true, timeoutMs: 80 });
      sample = flat(128);
      toDocumentCapture();
      await until(() => expect(ctrl.manualOffered()).toBe(true));
      expect(ctrl.autoPaused()).toBe(false);
      sample = page('left');
      await until(() => expect(store.captureRequirement).toHaveBeenCalledTimes(1));
      expect(store.captureRequirement.mock.calls[0][2]).toBeUndefined();
      await until(() => expect(ctrl.lastCaptured()).toBe('Photo page of Passport'));
      expect(ctrl.manualOffered()).toBe(false); // the next page starts its own wait
    });

    it('sends an unreadable document once, marked as manual, however often it is pressed', async () => {
      setUp({ manualFallback: true, timeoutMs: 80 });
      refuse('DOCUMENT_NOT_RECOGNISED');
      toDocumentCapture();
      await until(() => expect(ctrl.manualOffered()).toBe(true));
      expect(store.captureRequirement).not.toHaveBeenCalled();
      await Promise.all([ctrl.captureManually(), ctrl.captureManually()]);
      expect(store.captureRequirement).toHaveBeenCalledTimes(1);
      expect(store.captureRequirement.mock.calls[0][2]).toBe('MANUAL_FALLBACK');
    });

    it.each(['BLURRY', 'WRONG_DOCUMENT', 'SAME_PAGE_AS_BEFORE'])('applies the same check to a manual photo: %s is not sent', async (issue) => {
      setUp({ manualFallback: true, timeoutMs: 80 });
      refuse(issue);
      toDocumentCapture();
      await until(() => expect(ctrl.manualOffered()).toBe(true));
      await ctrl.captureManually();
      await settle();
      expect(store.captureRequirement).not.toHaveBeenCalled();
      expect(ctrl.lastCaptured()).toBeNull();
      expect(ctrl.manualOffered()).toBe(true);
    });

    it('drops an automatic check still in flight, so only the manual frame is uploaded', async () => {
      setUp({ manualFallback: true, timeoutMs: 80 });
      refuse('CUT_OFF');
      toDocumentCapture();
      await until(() => expect(ctrl.manualOffered()).toBe(true));
      let release!: () => void;
      store.captureCheck.mockReset();
      store.captureCheck
        .mockImplementationOnce(async () => {
          await new Promise<void>((r) => (release = r));
          return { ready: true, issues: [], detectedType: 'PASSPORT' };
        })
        .mockImplementation(async () => ({ ready: true, issues: [], detectedType: 'PASSPORT' }));
      await until(() => expect(release).toBeDefined());
      await ctrl.captureManually();
      release();
      await settle();
      expect(store.captureRequirement).toHaveBeenCalledTimes(1);
      expect(store.captureRequirement.mock.calls[0][2]).toBe('MANUAL_FALLBACK');
    });

    it('sends nothing when the checking service is unavailable', async () => {
      setUp({ manualFallback: true, timeoutMs: 80 });
      store.captureCheck.mockRejectedValue(new ApiError(503, 'UNAVAILABLE', 'down'));
      toDocumentCapture();
      await until(() => expect(ctrl.manualOffered()).toBe(true));
      await ctrl.captureManually();
      expect(store.captureRequirement).not.toHaveBeenCalled();
      await until(() => expect(ctrl.auto().hint).toContain('not available'));
    });
  });

  describe('asking for a person without liveness', () => {
    it('sends one photo and uploads nothing else', async () => {
      setUp();
      sample = flat(128);
      const requestAssistedReview = vi.fn(async () => {
        throw new ApiError(409, 'CAPTURE_NOT_USABLE', 'Face the light.');
      });
      store['requestAssistedReview' as never] = requestAssistedReview as never;
      for (const e of ['SESSION_CREATED', 'PERMISSION_GRANTED', 'BEGIN_SELFIE', 'READY'] as const) ctrl.machine.send(e);
      await until(() => expect(ctrl.state()).toBe('SELFIE_CAPTURE'));
      await ctrl.requestAssistedReview();
      expect(requestAssistedReview).toHaveBeenCalledTimes(1);
      await until(() => expect(ctrl.auto().hint).toBe('Face the light.')); // the server's reason stays on screen
      expect(store.capture).not.toHaveBeenCalled();
    });
  });

  it('picks a reconnected camera up again without a click', async () => {
    setUp();
    sample = null;
    toDocumentCapture();
    camera.status.set('unavailable');
    await until(() => expect(ctrl.state()).toBe('ERROR'));
    camera.status.set('idle');
    camera.deviceChanges.set(1);
    await until(() => expect(camera.start).toHaveBeenCalled());
  });

  it('captures the selfie by itself when liveness is off', async () => {
    setUp();
    for (const e of ['SESSION_CREATED', 'PERMISSION_GRANTED', 'BEGIN_SELFIE', 'READY'] as const) ctrl.machine.send(e);
    await until(() => expect(store.capture).toHaveBeenCalledTimes(1));
    expect(store.captureCheck.mock.calls[0][0]).toEqual({ selfie: true });
  });

  it('leaves the selfie to the liveness check when liveness is on', async () => {
    setUp({}, true);
    store['startLivenessStream' as never] = vi.fn(async () => { throw new ApiError(409, 'X', 'x'); }) as never;
    for (const e of ['SESSION_CREATED', 'PERMISSION_GRANTED', 'BEGIN_SELFIE', 'READY'] as const) ctrl.machine.send(e);
    TestBed.tick();
    await settle();
    expect(store.captureCheck).not.toHaveBeenCalled();
    expect(store.capture).not.toHaveBeenCalled();
  });
});
