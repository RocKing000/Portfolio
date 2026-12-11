/**
 * Camera interaction state machine.
 *
 * Pure TypeScript (no Angular): it owns the *client-side* interaction state of the camera
 * workspace (preparing, capturing, previewing, waiting for processing). Workflow progression
 * remains authoritative on the backend: transitions that move between workflow stations are
 * driven by events derived from the backend session state (see {@link deriveSyncEvent}).
 *
 * Features: declarative transition table, guards, entry / exit actions, per-state timeouts,
 * rejected-event tracking, transition history and listeners.
 */

export type CameraState =
  | 'INITIALIZING'
  | 'CAMERA_PERMISSION_REQUIRED'
  | 'CAMERA_READY'
  | 'DOCUMENT_CAPTURE_PREPARATION'
  | 'DOCUMENT_FRONT_CAPTURE'
  | 'DOCUMENT_FRONT_PREVIEW'
  | 'DOCUMENT_BACK_CAPTURE'
  | 'DOCUMENT_BACK_PREVIEW'
  | 'DOCUMENT_CAPTURE_COMPLETED'
  | 'OCR_PROCESSING'
  | 'DOCUMENT_VALIDATION'
  | 'SELFIE_PREPARATION'
  | 'SELFIE_CAPTURE'
  | 'SELFIE_PREVIEW'
  | 'FACE_MATCHING'
  | 'LIVENESS_CHECK'
  | 'FINAL_PROCESSING'
  | 'COMPLETED'
  | 'ERROR'
  | 'RETRY_REQUIRED';

export type CameraEventType =
  | 'SESSION_CREATED'
  | 'PERMISSION_GRANTED'
  | 'PERMISSION_DENIED'
  | 'CAMERA_ERROR'
  | 'BEGIN_DOCUMENT'
  | 'EXPECT_BACK'
  | 'BEGIN_SELFIE'
  | 'READY'
  | 'FRAME_CAPTURED'
  | 'RETAKE'
  | 'CONFIRM'
  | 'UPLOAD_STARTED'
  | 'UPLOAD_REJECTED'
  | 'STEP'
  | 'PROCESSING_DONE'
  | 'PROCESSING_PENDING'
  | 'PROCESSING_TIMEOUT'
  | 'CAPTURE_TIMEOUT'
  | 'RETRY'
  | 'RESUME_PROCESSING'
  | 'FINISH'
  | 'RECOVER'
  | 'RESET';

export interface CameraEvent {
  type: CameraEventType;
  /** Optional human-readable reason (errors, retries). */
  message?: string;
}

/** Capture / verification requirements taken from the session's workflow snapshot. */
export interface CameraRequirements {
  documentCaptureEnabled: boolean;
  requireBackSide: boolean;
  selfieCaptureEnabled: boolean;
  faceMatchEnabled: boolean;
  livenessEnabled: boolean;
  /** Capture-station timeout in ms (from the backend station configuration). 0 disables. */
  captureTimeoutMs: number;
}

export interface CameraContext extends CameraRequirements {
  lastError: string | null;
  retryMessage: string | null;
  /** Which automatic station is waiting when processing is pending. */
  pendingProcessing: 'DOCUMENT' | 'BIOMETRIC' | null;
}

export const DEFAULT_REQUIREMENTS: CameraRequirements = {
  documentCaptureEnabled: true,
  requireBackSide: true,
  selfieCaptureEnabled: true,
  faceMatchEnabled: true,
  livenessEnabled: true,
  captureTimeoutMs: 0,
};

type Guard = (ctx: CameraContext) => boolean;

interface TransitionDef {
  target: CameraState;
  guard?: Guard;
}

type TransitionTable = Partial<Record<CameraState, Partial<Record<CameraEventType, TransitionDef[]>>>>;

const to = (target: CameraState, guard?: Guard): TransitionDef[] => [{ target, guard }];

const PROCESSING_OUTCOMES: Partial<Record<CameraEventType, TransitionDef[]>> = {
  BEGIN_SELFIE: to('SELFIE_PREPARATION'),
  BEGIN_DOCUMENT: to('DOCUMENT_CAPTURE_PREPARATION'),
  RETRY: to('RETRY_REQUIRED'),
  PROCESSING_PENDING: to('RETRY_REQUIRED'),
  PROCESSING_TIMEOUT: to('ERROR'),
  UPLOAD_REJECTED: to('RETRY_REQUIRED'),
  FINISH: to('COMPLETED'),
};

const PREVIEW_OR_CAPTURE_SYNC: Partial<Record<CameraEventType, TransitionDef[]>> = {
  FINISH: to('COMPLETED'),
  RETRY: to('RETRY_REQUIRED'),
};

export const TRANSITIONS: TransitionTable = {
  INITIALIZING: {
    SESSION_CREATED: to('CAMERA_PERMISSION_REQUIRED'),
    FINISH: to('COMPLETED'),
  },
  CAMERA_PERMISSION_REQUIRED: {
    PERMISSION_GRANTED: to('CAMERA_READY'),
    PERMISSION_DENIED: to('ERROR'),
    FINISH: to('COMPLETED'),
  },
  CAMERA_READY: {
    BEGIN_DOCUMENT: to('DOCUMENT_CAPTURE_PREPARATION'),
    EXPECT_BACK: to('DOCUMENT_BACK_CAPTURE'),
    BEGIN_SELFIE: to('SELFIE_PREPARATION'),
    PROCESSING_PENDING: to('RETRY_REQUIRED'),
    FINISH: to('COMPLETED'),
  },
  DOCUMENT_CAPTURE_PREPARATION: {
    READY: to('DOCUMENT_FRONT_CAPTURE'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  DOCUMENT_FRONT_CAPTURE: {
    FRAME_CAPTURED: to('DOCUMENT_FRONT_PREVIEW'),
    CAPTURE_TIMEOUT: to('DOCUMENT_FRONT_CAPTURE'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  DOCUMENT_FRONT_PREVIEW: {
    RETAKE: to('DOCUMENT_FRONT_CAPTURE'),
    // With a back side required the front is uploaded and the backend answers EXPECT_BACK.
    CONFIRM: to('DOCUMENT_CAPTURE_COMPLETED', (c) => !c.requireBackSide),
    EXPECT_BACK: to('DOCUMENT_BACK_CAPTURE'),
    UPLOAD_REJECTED: to('DOCUMENT_FRONT_CAPTURE'),
    CAPTURE_TIMEOUT: to('DOCUMENT_FRONT_CAPTURE'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  DOCUMENT_BACK_CAPTURE: {
    FRAME_CAPTURED: to('DOCUMENT_BACK_PREVIEW'),
    CAPTURE_TIMEOUT: to('DOCUMENT_CAPTURE_PREPARATION'),
    BEGIN_DOCUMENT: to('DOCUMENT_CAPTURE_PREPARATION'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  DOCUMENT_BACK_PREVIEW: {
    RETAKE: to('DOCUMENT_BACK_CAPTURE'),
    CONFIRM: to('DOCUMENT_CAPTURE_COMPLETED'),
    UPLOAD_REJECTED: to('DOCUMENT_BACK_CAPTURE'),
    CAPTURE_TIMEOUT: to('DOCUMENT_CAPTURE_PREPARATION'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  DOCUMENT_CAPTURE_COMPLETED: {
    UPLOAD_STARTED: to('OCR_PROCESSING'),
    ...PROCESSING_OUTCOMES,
  },
  OCR_PROCESSING: {
    STEP: to('DOCUMENT_VALIDATION'),
    ...PROCESSING_OUTCOMES,
  },
  DOCUMENT_VALIDATION: {
    ...PROCESSING_OUTCOMES,
  },
  SELFIE_PREPARATION: {
    READY: to('SELFIE_CAPTURE'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  SELFIE_CAPTURE: {
    FRAME_CAPTURED: to('SELFIE_PREVIEW'),
    CAPTURE_TIMEOUT: to('SELFIE_CAPTURE'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  SELFIE_PREVIEW: {
    RETAKE: to('SELFIE_CAPTURE'),
    CONFIRM: [
      { target: 'FACE_MATCHING', guard: (c) => c.faceMatchEnabled },
      { target: 'LIVENESS_CHECK', guard: (c) => c.livenessEnabled },
      { target: 'FINAL_PROCESSING' },
    ],
    UPLOAD_REJECTED: to('SELFIE_CAPTURE'),
    CAPTURE_TIMEOUT: to('SELFIE_CAPTURE'),
    ...PREVIEW_OR_CAPTURE_SYNC,
  },
  FACE_MATCHING: {
    STEP: [{ target: 'LIVENESS_CHECK', guard: (c) => c.livenessEnabled }],
    PROCESSING_DONE: to('FINAL_PROCESSING'),
    ...PROCESSING_OUTCOMES,
  },
  LIVENESS_CHECK: {
    PROCESSING_DONE: to('FINAL_PROCESSING'),
    ...PROCESSING_OUTCOMES,
  },
  FINAL_PROCESSING: {
    ...PROCESSING_OUTCOMES,
  },
  COMPLETED: {
    RESET: to('INITIALIZING'),
  },
  ERROR: {
    RECOVER: to('CAMERA_PERMISSION_REQUIRED'),
    FINISH: to('COMPLETED'),
    RESET: to('INITIALIZING'),
  },
  RETRY_REQUIRED: {
    BEGIN_DOCUMENT: to('DOCUMENT_CAPTURE_PREPARATION'),
    EXPECT_BACK: to('DOCUMENT_BACK_CAPTURE'),
    BEGIN_SELFIE: to('SELFIE_PREPARATION'),
    RESUME_PROCESSING: [
      { target: 'OCR_PROCESSING', guard: (c) => c.pendingProcessing === 'DOCUMENT' },
      { target: 'FACE_MATCHING', guard: (c) => c.pendingProcessing === 'BIOMETRIC' && c.faceMatchEnabled },
      { target: 'LIVENESS_CHECK', guard: (c) => c.pendingProcessing === 'BIOMETRIC' && c.livenessEnabled },
      { target: 'FINAL_PROCESSING' },
    ],
    PROCESSING_PENDING: to('RETRY_REQUIRED'),
    FINISH: to('COMPLETED'),
  },
};

/** Events accepted from every non-terminal state. */
const GLOBAL: Partial<Record<CameraEventType, CameraState>> = {
  CAMERA_ERROR: 'ERROR',
  RESET: 'INITIALIZING',
};

export const TERMINAL_STATES: ReadonlySet<CameraState> = new Set(['COMPLETED']);
export const CAPTURE_STATES: ReadonlySet<CameraState> = new Set([
  'DOCUMENT_FRONT_CAPTURE',
  'DOCUMENT_BACK_CAPTURE',
  'SELFIE_CAPTURE',
]);
export const PREVIEW_STATES: ReadonlySet<CameraState> = new Set([
  'DOCUMENT_FRONT_PREVIEW',
  'DOCUMENT_BACK_PREVIEW',
  'SELFIE_PREVIEW',
]);
export const PROCESSING_STATES: ReadonlySet<CameraState> = new Set([
  'DOCUMENT_CAPTURE_COMPLETED',
  'OCR_PROCESSING',
  'DOCUMENT_VALIDATION',
  'FACE_MATCHING',
  'LIVENESS_CHECK',
  'FINAL_PROCESSING',
]);

export interface StateTimeout {
  ms: number | ((ctx: CameraContext) => number);
  event: CameraEventType;
}

/** Default per-state timeouts. Capture timeouts come from the backend station configuration. */
export const DEFAULT_TIMEOUTS: Partial<Record<CameraState, StateTimeout>> = {
  DOCUMENT_CAPTURE_PREPARATION: { ms: 2200, event: 'READY' },
  SELFIE_PREPARATION: { ms: 2200, event: 'READY' },
  OCR_PROCESSING: { ms: 1400, event: 'STEP' },
  FACE_MATCHING: { ms: 1400, event: 'STEP' },
  // Real OCR of front and back runs here (bounded server-side by the 60 s processing timeout plus queueing).
  DOCUMENT_VALIDATION: { ms: 120_000, event: 'PROCESSING_TIMEOUT' },
  LIVENESS_CHECK: { ms: 60_000, event: 'PROCESSING_TIMEOUT' },
  FINAL_PROCESSING: { ms: 60_000, event: 'PROCESSING_TIMEOUT' },
  DOCUMENT_FRONT_CAPTURE: { ms: (c) => c.captureTimeoutMs, event: 'CAPTURE_TIMEOUT' },
  DOCUMENT_BACK_CAPTURE: { ms: (c) => c.captureTimeoutMs, event: 'CAPTURE_TIMEOUT' },
  SELFIE_CAPTURE: { ms: (c) => c.captureTimeoutMs, event: 'CAPTURE_TIMEOUT' },
};

export interface Scheduler {
  setTimeout(fn: () => void, ms: number): unknown;
  clearTimeout(handle: unknown): void;
}

const defaultScheduler: Scheduler = {
  setTimeout: (fn, ms) => globalThis.setTimeout(fn, ms),
  clearTimeout: (h) => globalThis.clearTimeout(h as ReturnType<typeof setTimeout>),
};

export type StateAction = (ctx: CameraContext, event: CameraEvent) => void;

export interface TransitionRecord {
  from: CameraState;
  to: CameraState;
  event: CameraEventType;
  at: number;
}

export type StateListener = (state: CameraState, record: TransitionRecord | null) => void;

export class CameraStateMachine {
  private _state: CameraState = 'INITIALIZING';
  private readonly ctx: CameraContext;
  private timer: unknown = null;
  private readonly listeners = new Set<StateListener>();
  private readonly entryActions = new Map<CameraState, StateAction[]>();
  private readonly exitActions = new Map<CameraState, StateAction[]>();
  private dispatching = false;
  private readonly queue: CameraEvent[] = [];
  readonly history: TransitionRecord[] = [];
  readonly rejected: { state: CameraState; event: CameraEventType }[] = [];

  constructor(
    requirements: Partial<CameraRequirements> = {},
    private readonly timeouts: Partial<Record<CameraState, StateTimeout>> = DEFAULT_TIMEOUTS,
    private readonly scheduler: Scheduler = defaultScheduler,
  ) {
    this.ctx = { ...DEFAULT_REQUIREMENTS, ...requirements, lastError: null, retryMessage: null, pendingProcessing: null };
  }

  get state(): CameraState {
    return this._state;
  }

  get context(): Readonly<CameraContext> {
    return this.ctx;
  }

  get isTerminal(): boolean {
    return TERMINAL_STATES.has(this._state);
  }

  configure(requirements: Partial<CameraRequirements & Pick<CameraContext, 'pendingProcessing'>>): void {
    Object.assign(this.ctx, requirements);
  }

  onEnter(state: CameraState, action: StateAction): this {
    this.entryActions.set(state, [...(this.entryActions.get(state) ?? []), action]);
    return this;
  }

  onExit(state: CameraState, action: StateAction): this {
    this.exitActions.set(state, [...(this.exitActions.get(state) ?? []), action]);
    return this;
  }

  subscribe(listener: StateListener): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  /** Returns the target state for an event without changing anything (null if not allowed). */
  peek(event: CameraEventType): CameraState | null {
    const defs = TRANSITIONS[this._state]?.[event];
    const def = defs?.find((d) => !d.guard || d.guard(this.ctx));
    if (def) return def.target;
    if (!this.isTerminal && GLOBAL[event]) return GLOBAL[event]!;
    return null;
  }

  can(event: CameraEventType): boolean {
    return this.peek(event) !== null;
  }

  /**
   * Dispatches an event. Returns true when a transition happened. Events raised from inside
   * entry/exit actions are queued and processed after the current transition completes.
   */
  send(event: CameraEvent | CameraEventType): boolean {
    const e = typeof event === 'string' ? { type: event } : event;
    if (this.dispatching) {
      this.queue.push(e);
      return true;
    }
    const result = this.dispatch(e);
    while (this.queue.length) this.dispatch(this.queue.shift()!);
    return result;
  }

  dispose(): void {
    this.clearTimer();
    this.listeners.clear();
  }

  private dispatch(e: CameraEvent): boolean {
    const target = this.peek(e.type);
    if (target === null) {
      this.rejected.push({ state: this._state, event: e.type });
      return false;
    }
    const from = this._state;
    this.dispatching = true;
    try {
      this.clearTimer();
      for (const a of this.exitActions.get(from) ?? []) a(this.ctx, e);

      if (target === 'ERROR') this.ctx.lastError = e.message ?? this.ctx.lastError ?? 'Unexpected camera error';
      if (target === 'RETRY_REQUIRED') this.ctx.retryMessage = e.message ?? null;
      if (from === 'ERROR' && target !== 'ERROR') this.ctx.lastError = null;
      if (target === 'INITIALIZING') {
        this.ctx.lastError = null;
        this.ctx.retryMessage = null;
        this.ctx.pendingProcessing = null;
      }

      this._state = target;
      const record: TransitionRecord = { from, to: target, event: e.type, at: Date.now() };
      this.history.push(record);
      if (this.history.length > 200) this.history.shift();

      for (const a of this.entryActions.get(target) ?? []) a(this.ctx, e);
      this.armTimer();
      this.listeners.forEach((l) => l(this._state, record));
      return true;
    } finally {
      this.dispatching = false;
    }
  }

  private armTimer(): void {
    const t = this.timeouts[this._state];
    if (!t) return;
    const ms = typeof t.ms === 'function' ? t.ms(this.ctx) : t.ms;
    if (!ms || ms <= 0) return;
    const stateAtArm = this._state;
    this.timer = this.scheduler.setTimeout(() => {
      this.timer = null;
      if (this._state === stateAtArm) this.send({ type: t.event, message: 'Timed out' });
    }, ms);
  }

  private clearTimer(): void {
    if (this.timer !== null) {
      this.scheduler.clearTimeout(this.timer);
      this.timer = null;
    }
  }
}

// Backend synchronisation

/** Subset of the backend session state needed to derive the camera state. */
export interface BackendSnapshot {
  status: string;
  isTerminal: boolean;
  currentStation: string;
  expectedCapture: string | null;
  processingPending: boolean;
  statusMessage: string | null;
  /** Requirement-driven sessions have no evidence-type expectation; the document station itself is the signal. */
  usesRequirements?: boolean;
}

/**
 * Maps the authoritative backend session state to the camera event that moves the local
 * machine to the matching interaction state. `retryHappened` is true when the latest backend
 * response scheduled a re-capture.
 */
export function deriveSyncEvent(s: BackendSnapshot, retryHappened: boolean): CameraEvent | null {
  if (s.isTerminal) return { type: 'FINISH' };
  if (s.processingPending) return { type: 'PROCESSING_PENDING', message: s.statusMessage ?? 'Processing is pending.' };
  if (retryHappened) return { type: 'RETRY', message: s.statusMessage ?? 'Please capture again.' };
  switch (s.expectedCapture) {
    case 'DOCUMENT_FRONT':
      return { type: 'BEGIN_DOCUMENT' };
    case 'DOCUMENT_BACK':
      return { type: 'EXPECT_BACK' };
    case 'SELFIE':
      return { type: 'BEGIN_SELFIE' };
    default:
      return s.usesRequirements && s.currentStation === 'DOCUMENT_CAPTURE' ? { type: 'BEGIN_DOCUMENT' } : null;
  }
}

export function requirementsFromStations(
  stations: {
    key: string;
    isEnabled: boolean;
    requireBackSide: boolean;
    timeoutSeconds: number;
    faceMatchEnabled?: boolean;
    livenessEnabled?: boolean;
  }[],
): Partial<CameraRequirements> {
  const doc = stations.find((s) => s.key === 'DOCUMENT_CAPTURE');
  const selfie = stations.find((s) => s.key === 'SELFIE_CAPTURE');
  const bio = stations.find((s) => s.key === 'BIOMETRIC_VERIFICATION');
  const bioEnabled = bio?.isEnabled ?? true;
  return {
    documentCaptureEnabled: doc?.isEnabled ?? true,
    requireBackSide: doc?.requireBackSide ?? true,
    selfieCaptureEnabled: selfie?.isEnabled ?? true,
    faceMatchEnabled: bioEnabled && (bio?.faceMatchEnabled ?? true),
    livenessEnabled: bioEnabled && (bio?.livenessEnabled ?? true),
    captureTimeoutMs: Math.max(doc?.timeoutSeconds ?? 0, selfie?.timeoutSeconds ?? 0) * 1000,
  };
}
