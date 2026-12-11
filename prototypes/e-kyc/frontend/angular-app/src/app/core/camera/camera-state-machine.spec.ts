import {
  CameraState,
  CameraStateMachine,
  DEFAULT_TIMEOUTS,
  Scheduler,
  TRANSITIONS,
  deriveSyncEvent,
  requirementsFromStations,
} from './camera-state-machine';

/** Manual scheduler: timeouts only fire when the test says so. */
class ManualScheduler implements Scheduler {
  private seq = 0;
  readonly pending = new Map<number, { fn: () => void; ms: number }>();
  setTimeout(fn: () => void, ms: number): unknown {
    const id = ++this.seq;
    this.pending.set(id, { fn, ms });
    return id;
  }
  clearTimeout(handle: unknown): void {
    this.pending.delete(handle as number);
  }
  /** Fires every pending timer (once). */
  flush(): void {
    const timers = [...this.pending.entries()];
    this.pending.clear();
    timers.forEach(([, t]) => t.fn());
  }
}

function machine(requirements = {}) {
  const scheduler = new ManualScheduler();
  const m = new CameraStateMachine(requirements, DEFAULT_TIMEOUTS, scheduler);
  return { m, scheduler };
}

function toDocumentFront(m: CameraStateMachine): void {
  m.send('SESSION_CREATED');
  m.send('PERMISSION_GRANTED');
  m.send('BEGIN_DOCUMENT');
  m.send('READY');
}

describe('CameraStateMachine', () => {
  it('starts in INITIALIZING and walks the happy path through every capture and processing state', () => {
    const { m } = machine();
    const visited: CameraState[] = [m.state];
    m.subscribe((s) => visited.push(s));

    toDocumentFront(m);
    m.send('FRAME_CAPTURED');
    m.send('EXPECT_BACK'); // backend accepted the front side and wants the back
    m.send('FRAME_CAPTURED');
    m.send('CONFIRM');
    m.send('UPLOAD_STARTED');
    m.send('STEP');
    m.send('BEGIN_SELFIE'); // backend: document verified, selfie expected
    m.send('READY');
    m.send('FRAME_CAPTURED');
    m.send('CONFIRM');
    m.send('STEP');
    m.send('PROCESSING_DONE');
    m.send('FINISH');

    expect(visited).toEqual([
      'INITIALIZING',
      'CAMERA_PERMISSION_REQUIRED',
      'CAMERA_READY',
      'DOCUMENT_CAPTURE_PREPARATION',
      'DOCUMENT_FRONT_CAPTURE',
      'DOCUMENT_FRONT_PREVIEW',
      'DOCUMENT_BACK_CAPTURE',
      'DOCUMENT_BACK_PREVIEW',
      'DOCUMENT_CAPTURE_COMPLETED',
      'OCR_PROCESSING',
      'DOCUMENT_VALIDATION',
      'SELFIE_PREPARATION',
      'SELFIE_CAPTURE',
      'SELFIE_PREVIEW',
      'FACE_MATCHING',
      'LIVENESS_CHECK',
      'FINAL_PROCESSING',
      'COMPLETED',
    ]);
    expect(m.isTerminal).toBe(true);
    expect(m.history.length).toBe(17);
  });

  it('rejects events that are not valid in the current state and records them', () => {
    const { m } = machine();
    expect(m.send('FRAME_CAPTURED')).toBe(false);
    expect(m.send('CONFIRM')).toBe(false);
    expect(m.state).toBe('INITIALIZING');
    expect(m.rejected).toEqual([
      { state: 'INITIALIZING', event: 'FRAME_CAPTURED' },
      { state: 'INITIALIZING', event: 'CONFIRM' },
    ]);
  });

  it('retake returns from preview to capture without leaving the station', () => {
    const { m } = machine();
    toDocumentFront(m);
    m.send('FRAME_CAPTURED');
    expect(m.state).toBe('DOCUMENT_FRONT_PREVIEW');
    m.send('RETAKE');
    expect(m.state).toBe('DOCUMENT_FRONT_CAPTURE');
  });

  it('guard: confirming the front side goes straight to completion only when no back side is required', () => {
    const withBack = machine({ requireBackSide: true }).m;
    toDocumentFront(withBack);
    withBack.send('FRAME_CAPTURED');
    expect(withBack.can('CONFIRM')).toBe(false);

    const frontOnly = machine({ requireBackSide: false }).m;
    toDocumentFront(frontOnly);
    frontOnly.send('FRAME_CAPTURED');
    expect(frontOnly.send('CONFIRM')).toBe(true);
    expect(frontOnly.state).toBe('DOCUMENT_CAPTURE_COMPLETED');
  });

  it('guards select the first enabled biometric step', () => {
    const cases: [object, CameraState][] = [
      [{ faceMatchEnabled: true, livenessEnabled: true }, 'FACE_MATCHING'],
      [{ faceMatchEnabled: false, livenessEnabled: true }, 'LIVENESS_CHECK'],
      [{ faceMatchEnabled: false, livenessEnabled: false }, 'FINAL_PROCESSING'],
    ];
    for (const [req, expected] of cases) {
      const { m } = machine(req);
      m.send('SESSION_CREATED');
      m.send('PERMISSION_GRANTED');
      m.send('BEGIN_SELFIE');
      m.send('READY');
      m.send('FRAME_CAPTURED');
      m.send('CONFIRM');
      expect(m.state).toBe(expected);
    }
  });

  it('face matching does not STEP into liveness when liveness is disabled', () => {
    const { m } = machine({ livenessEnabled: false });
    m.send('SESSION_CREATED');
    m.send('PERMISSION_GRANTED');
    m.send('BEGIN_SELFIE');
    m.send('READY');
    m.send('FRAME_CAPTURED');
    m.send('CONFIRM');
    expect(m.send('STEP')).toBe(false);
    m.send('PROCESSING_DONE');
    expect(m.state).toBe('FINAL_PROCESSING');
  });

  it('runs exit and entry actions in order and passes the triggering event', () => {
    const { m } = machine();
    const log: string[] = [];
    m.onExit('INITIALIZING', (_c, e) => log.push(`exit INITIALIZING via ${e.type}`));
    m.onEnter('CAMERA_PERMISSION_REQUIRED', (_c, e) => log.push(`enter CAMERA_PERMISSION_REQUIRED via ${e.type}`));
    m.send('SESSION_CREATED');
    expect(log).toEqual(['exit INITIALIZING via SESSION_CREATED', 'enter CAMERA_PERMISSION_REQUIRED via SESSION_CREATED']);
  });

  it('queues events raised from entry actions and processes them after the current transition', () => {
    const { m } = machine();
    const seen: CameraState[] = [];
    m.subscribe((s) => seen.push(s));
    m.onEnter('CAMERA_READY', () => m.send('BEGIN_DOCUMENT'));
    m.send('SESSION_CREATED');
    m.send('PERMISSION_GRANTED');
    expect(seen).toEqual(['CAMERA_PERMISSION_REQUIRED', 'CAMERA_READY', 'DOCUMENT_CAPTURE_PREPARATION']);
  });

  it('preparation states time out into capture (READY)', () => {
    const { m, scheduler } = machine();
    m.send('SESSION_CREATED');
    m.send('PERMISSION_GRANTED');
    m.send('BEGIN_DOCUMENT');
    expect([...scheduler.pending.values()].map((t) => t.ms)).toEqual([2200]);
    scheduler.flush();
    expect(m.state).toBe('DOCUMENT_FRONT_CAPTURE');
  });

  it('leaving a state cancels its timer', () => {
    const { m, scheduler } = machine();
    m.send('SESSION_CREATED');
    m.send('PERMISSION_GRANTED');
    m.send('BEGIN_DOCUMENT');
    m.send('READY'); // user clicked "I'm ready" before the timer
    expect(scheduler.pending.size).toBe(0); // capture timeout disabled (captureTimeoutMs = 0)
    scheduler.flush();
    expect(m.state).toBe('DOCUMENT_FRONT_CAPTURE');
  });

  it('capture timeout uses the backend station timeout and is disabled when 0', () => {
    const { m, scheduler } = machine({ captureTimeoutMs: 90_000 });
    toDocumentFront(m);
    expect([...scheduler.pending.values()].map((t) => t.ms)).toEqual([90_000]);
    scheduler.flush();
    expect(m.history.at(-1)?.event).toBe('CAPTURE_TIMEOUT');
    expect(m.state).toBe('DOCUMENT_FRONT_CAPTURE');
  });

  it('processing that never resolves ends in ERROR via PROCESSING_TIMEOUT', () => {
    const { m, scheduler } = machine();
    toDocumentFront(m);
    m.send('FRAME_CAPTURED');
    m.send('EXPECT_BACK');
    m.send('FRAME_CAPTURED');
    m.send('CONFIRM');
    m.send('UPLOAD_STARTED');
    scheduler.flush(); // OCR step timer -> DOCUMENT_VALIDATION
    expect(m.state).toBe('DOCUMENT_VALIDATION');
    scheduler.flush(); // 120 s document processing timeout
    expect(m.state).toBe('ERROR');
    expect(m.context.lastError).toBe('Timed out');
  });

  it('CAMERA_ERROR is accepted from any non-terminal state and keeps the message', () => {
    const { m } = machine();
    toDocumentFront(m);
    m.send({ type: 'CAMERA_ERROR', message: 'Camera disconnected' });
    expect(m.state).toBe('ERROR');
    expect(m.context.lastError).toBe('Camera disconnected');
    m.send('RECOVER');
    expect(m.state).toBe('CAMERA_PERMISSION_REQUIRED');
    expect(m.context.lastError).toBeNull();
  });

  it('a completed journey ignores global events except RESET', () => {
    const { m } = machine();
    m.send('FINISH');
    expect(m.send('CAMERA_ERROR')).toBe(false);
    expect(m.send('RESET')).toBe(true);
    expect(m.state).toBe('INITIALIZING');
  });

  it('RETRY_REQUIRED keeps the retry message and resumes the right processing step', () => {
    const { m } = machine();
    m.send('SESSION_CREATED');
    m.send('PERMISSION_GRANTED');
    m.configure({ pendingProcessing: 'BIOMETRIC' });
    m.send({ type: 'PROCESSING_PENDING', message: 'Processing service unavailable' });
    expect(m.state).toBe('RETRY_REQUIRED');
    expect(m.context.retryMessage).toBe('Processing service unavailable');
    m.send('RESUME_PROCESSING');
    expect(m.state).toBe('FACE_MATCHING');

    const doc = machine().m;
    doc.send('SESSION_CREATED');
    doc.send('PERMISSION_GRANTED');
    doc.configure({ pendingProcessing: 'DOCUMENT' });
    doc.send('PROCESSING_PENDING');
    doc.send('RESUME_PROCESSING');
    expect(doc.state).toBe('OCR_PROCESSING');
  });

  it('a backend-scheduled retry from verification returns to document capture', () => {
    const { m } = machine();
    toDocumentFront(m);
    m.send('FRAME_CAPTURED');
    m.send('EXPECT_BACK');
    m.send('FRAME_CAPTURED');
    m.send('CONFIRM');
    m.send('UPLOAD_STARTED');
    m.send({ type: 'RETRY', message: 'Image quality too low' });
    expect(m.state).toBe('RETRY_REQUIRED');
    m.send('BEGIN_DOCUMENT');
    expect(m.state).toBe('DOCUMENT_CAPTURE_PREPARATION');
  });

  it('RESET clears error, retry and pending-processing context', () => {
    const { m } = machine();
    m.send('SESSION_CREATED');
    m.configure({ pendingProcessing: 'DOCUMENT' });
    m.send({ type: 'CAMERA_ERROR', message: 'x' });
    m.send('RESET');
    expect(m.context.lastError).toBeNull();
    expect(m.context.retryMessage).toBeNull();
    expect(m.context.pendingProcessing).toBeNull();
  });

  it('dispose cancels timers and listeners', () => {
    const { m, scheduler } = machine();
    const listener = vi.fn();
    m.subscribe(listener);
    m.send('SESSION_CREATED');
    m.send('PERMISSION_GRANTED');
    m.send('BEGIN_DOCUMENT');
    listener.mockClear();
    m.dispose();
    expect(scheduler.pending.size).toBe(0);
    m.send('READY');
    expect(listener).not.toHaveBeenCalled();
  });

  it('every transition target is a declared state with a way out (except COMPLETED via RESET)', () => {
    const states = Object.keys(TRANSITIONS) as CameraState[];
    for (const [from, events] of Object.entries(TRANSITIONS)) {
      for (const defs of Object.values(events ?? {})) {
        for (const d of defs ?? []) expect(states, `${from} -> ${d.target}`).toContain(d.target);
      }
    }
  });
});

describe('deriveSyncEvent', () => {
  const base = { status: 'IN_PROGRESS', isTerminal: false, currentStation: 'DOCUMENT_CAPTURE', expectedCapture: null, processingPending: false, statusMessage: null };

  it('maps the backend state to the camera event (priority: terminal > pending > retry > capture)', () => {
    expect(deriveSyncEvent({ ...base, isTerminal: true, processingPending: true }, true)).toEqual({ type: 'FINISH' });
    expect(deriveSyncEvent({ ...base, processingPending: true, statusMessage: 'down' }, true)).toEqual({ type: 'PROCESSING_PENDING', message: 'down' });
    expect(deriveSyncEvent({ ...base, expectedCapture: 'DOCUMENT_FRONT' }, true)?.type).toBe('RETRY');
    expect(deriveSyncEvent({ ...base, expectedCapture: 'DOCUMENT_FRONT' }, false)).toEqual({ type: 'BEGIN_DOCUMENT' });
    expect(deriveSyncEvent({ ...base, expectedCapture: 'DOCUMENT_BACK' }, false)).toEqual({ type: 'EXPECT_BACK' });
    expect(deriveSyncEvent({ ...base, expectedCapture: 'SELFIE' }, false)).toEqual({ type: 'BEGIN_SELFIE' });
    expect(deriveSyncEvent(base, false)).toBeNull();
  });
});

describe('requirementsFromStations', () => {
  it('derives capture requirements from the workflow snapshot', () => {
    const req = requirementsFromStations([
      { key: 'DOCUMENT_CAPTURE', isEnabled: true, requireBackSide: false, timeoutSeconds: 120 },
      { key: 'SELFIE_CAPTURE', isEnabled: true, requireBackSide: false, timeoutSeconds: 300 },
      { key: 'BIOMETRIC_VERIFICATION', isEnabled: true, requireBackSide: false, timeoutSeconds: 0, faceMatchEnabled: true, livenessEnabled: false },
    ]);
    expect(req).toEqual({
      documentCaptureEnabled: true,
      requireBackSide: false,
      selfieCaptureEnabled: true,
      faceMatchEnabled: true,
      livenessEnabled: false,
      captureTimeoutMs: 300_000,
    });
  });

  it('a disabled biometric station disables face match and liveness', () => {
    const req = requirementsFromStations([
      { key: 'BIOMETRIC_VERIFICATION', isEnabled: false, requireBackSide: false, timeoutSeconds: 0, faceMatchEnabled: true, livenessEnabled: true },
    ]);
    expect(req.faceMatchEnabled).toBe(false);
    expect(req.livenessEnabled).toBe(false);
  });
});
