import { Injectable, OnDestroy, computed, effect, inject, signal, untracked } from '@angular/core';
import { ApiError, CaptureMethod, EvidenceType, LivenessStream, LivenessStreamResult, SessionState } from '../models/api.models';
import { KycSessionStore } from '../session/kyc-session.store';
import {
  AUTO_CAPTURE_OPTIONS,
  AutoPhase,
  CHANGED_ABOVE,
  FrameStats,
  analyseFrame,
  difference,
  issueMessage,
  localIssue,
} from './auto-capture';
import { CameraService, CapturedFrame } from './camera.service';
import { guidanceFor } from './camera-guidance';
import {
  CAPTURE_STATES,
  CameraContext,
  CameraState,
  CameraStateMachine,
  PREVIEW_STATES,
  PROCESSING_STATES,
  deriveSyncEvent,
  requirementsFromStations,
} from './camera-state-machine';

/** The only check failures a manual frame may be sent despite: the server then routes the case to a person. */
const UNREADABLE: ReadonlySet<string> = new Set(['NO_DOCUMENT_TEXT', 'DOCUMENT_NOT_RECOGNISED']);

const pause = (ms: number) => new Promise((r) => setTimeout(r, ms));

/** How often the journey re-reads the backend state (expiry, review decisions, information requests). */
export const SESSION_WATCH_INTERVAL_MS = 15_000;

/** Automated liveness: pacing of the frame loop. Frames are sent one at a time, so a slow server simply lowers the rate. */
export const LIVENESS_FRAME_INTERVAL_MS = 130;
export const LIVENESS_FRAME_WIDTH = 960;
const LIVENESS_RETRY_MS = 700;
const LIVENESS_MAX_FAILURES = 8;

/** Journey states that need a live camera feed (preview, upload and processing do not). */
const LIVE_FEED_STATES: ReadonlySet<string> = new Set([
  'DOCUMENT_CAPTURE_PREPARATION', 'DOCUMENT_FRONT_CAPTURE', 'DOCUMENT_BACK_CAPTURE', 'SELFIE_PREPARATION', 'SELFIE_CAPTURE',
]);

/**
 * Orchestrates one KYC journey on the single persistent screen:
 * camera state machine (interaction) + camera service (media) + session store (backend).
 * Provided by the journey page so it lives exactly as long as the screen.
 */
@Injectable()
export class KycJourneyController implements OnDestroy {
  readonly store = inject(KycSessionStore);
  readonly camera = inject(CameraService);
  readonly machine = new CameraStateMachine();

  readonly state = signal<CameraState>(this.machine.state);
  readonly context = signal<Readonly<CameraContext>>({ ...this.machine.context });
  readonly preview = signal<CapturedFrame | null>(null);
  readonly uploading = signal(false);
  readonly notice = signal<string | null>(null);
  /** Set when a reviewer reopened the session and asked the applicant for more information. */
  readonly infoRequest = signal<string | null>(null);

  /** The backend reports whether liveness is enabled. When it is, the selfie is taken automatically; there is no shutter. */
  readonly livenessEnabled = signal(false);
  readonly livenessRunning = signal(false);
  /** The server's latest instruction and progress. */
  readonly livenessView = signal<LivenessStream | null>(null);
  /** Set when the check stopped and waits for the applicant (try again, or ask for a person). */
  readonly livenessPrompt = signal<{ message: string; canRetry: boolean } | null>(null);
  /** The server's words for a selfie step that has finished, kept so they can be announced after the step has gone. */
  readonly livenessOutcome = signal('');
  private livenessRun = 0;
  /** Whether the server has said if liveness is on; until then the selfie is not captured by either path. */
  private readonly livenessKnown = signal(false);

  // automatic capture
  readonly autoOptions = inject(AUTO_CAPTURE_OPTIONS);
  readonly auto = signal<{ phase: AutoPhase; hint: string }>({ phase: 'preparing', hint: '' });
  /** Automatic capture is stopped: it gave up (no manual shutter), or the applicant's own capture is being handled. */
  readonly autoPaused = signal(false);
  /** Automatic capture has not managed this page or photo in time: the manual shutter is offered while it keeps looking. */
  readonly manualOffered = signal(false);
  /** Document capture ran out of time (server): nothing is captured automatically; the applicant can ask a person. */
  readonly captureTimedOut = computed(() => !!this.store.session()?.captureTimedOut);
  private waitingFor = { key: '', since: 0 };
  private carriedHint = '';
  private uploadMethod: CaptureMethod | undefined;
  /** The last page or photo the server accepted. Set only after the upload succeeded. */
  readonly lastCaptured = signal<string | null>(null);
  private readonly autoRunning = signal(false);
  private autoRun = 0;
  /** Thumbnail of the last accepted page: for a moment the next page is not looked for until the picture changes. */
  private accepted: number[] | null = null;
  private uploadAccepted = false;
  private lostDeviceChanges = 0;

  readonly guidance = computed(() => {
    let g = guidanceFor(this.state(), this.context());
    // With automatic capture nothing is reviewed by hand: the preview is only on screen while the frame is being saved.
    if (PREVIEW_STATES.has(this.state())) return { ...g, headline: 'Saving the capture…', tips: [] };
    const t = this.store.captureTarget();
    if (this.store.documentChoices().length && this.state().startsWith('DOCUMENT_')) {
      return { ...g, headline: 'Choose your identity document', tips: ['One document is enough: pick it from the list.'] };
    }
    if (!this.store.usesRequirements() || !t) return g;
    // Requirement sessions name the document and side the server expects (the generic text always says front/back).
    const what = `${t.side.label.toUpperCase()} of ${t.item.name}`;
    switch (this.state()) {
      case 'DOCUMENT_CAPTURE_PREPARATION': return { ...g, headline: `Get your ${t.item.name} ready` };
      case 'DOCUMENT_FRONT_CAPTURE': return { ...g, headline: `Position the ${what} in the frame`, tips: t.side.instruction ? [t.side.instruction, ...g.tips] : g.tips };
      case 'DOCUMENT_FRONT_PREVIEW': return { ...g, headline: `Check the ${what} is sharp and readable` };
      default: return g;
    }
  });
  readonly isCapturing = computed(() => CAPTURE_STATES.has(this.state()));
  readonly isPreviewing = computed(() => PREVIEW_STATES.has(this.state()));
  readonly isProcessing = computed(() => PROCESSING_STATES.has(this.state()) || this.uploading());
  readonly isIdle = computed(() => this.state() === 'INITIALIZING');
  readonly isDone = computed(() => this.state() === 'COMPLETED');

  private readonly videoElement = signal<HTMLVideoElement | null>(null);
  private get video(): HTMLVideoElement | null {
    return this.videoElement();
  }
  private readonly unsubscribe: () => void;
  private readonly watchTimer: ReturnType<typeof setInterval>;
  private watching = false;

  constructor() {
    this.watchTimer = setInterval(() => void this.watch(), SESSION_WATCH_INTERVAL_MS);

    // The camera can fail after it started (device unplugged, taken by another app, track ended by the browser).
    // While the journey needs the live feed, surface that as an error with "Try again" instead of a dead shutter.
    // Re-evaluated on camera AND journey changes: a track that ended during preview/upload is caught when the
    // journey next needs the camera.
    effect(() => {
      const status = this.camera.status();
      const state = this.state();
      if (status !== 'error' && status !== 'unavailable' && status !== 'in-use') return;
      if (!LIVE_FEED_STATES.has(state)) return;
      untracked(() => this.machine.send({ type: 'CAMERA_ERROR', message: this.camera.error() ?? 'The camera stopped.' }));
    });
    // The automated check starts by itself once the selfie station is open and the camera is live.
    effect(() => {
      if (!this.livenessEnabled() || this.state() !== 'SELFIE_CAPTURE' || this.camera.status() !== 'active') return;
      if (this.livenessRunning() || this.livenessPrompt()) return;
      untracked(() => void this.runLiveness());
    });
    // Documents (and the selfie when liveness is off) are captured by themselves whenever a capture state has a live picture.
    effect(() => {
      const state = this.state();
      const ready = CAPTURE_STATES.has(state) && this.camera.status() === 'active' && !!this.videoElement();
      if (!ready || this.autoRunning() || this.autoPaused() || this.uploading()) return;
      if (state === 'SELFIE_CAPTURE' && (!this.livenessKnown() || this.livenessEnabled())) return;
      if (state !== 'SELFIE_CAPTURE' && this.captureTimedOut()) return;
      this.store.captureTarget(); // a different document or side restarts the search
      untracked(() => void this.runAutoCapture());
    });
    // A camera that was unplugged is picked up again when one appears; no click needed.
    effect(() => {
      const changes = this.camera.deviceChanges();
      const devices = this.camera.devices().length;
      untracked(() => {
        if (changes === this.lostDeviceChanges) return;
        this.lostDeviceChanges = changes;
        if (devices > 0 && this.state() === 'ERROR' && this.camera.status() !== 'denied') void this.retry();
      });
    });
    this.unsubscribe = this.machine.subscribe((s, record) => {
      this.state.set(s);
      this.context.set({ ...this.machine.context });
      if (record?.event === 'CAPTURE_TIMEOUT') void this.refreshAndSync();
    });

    // entry / exit actions
    this.machine
      .onEnter('DOCUMENT_CAPTURE_PREPARATION', () => {
        this.preview.set(null);
        this.autoPaused.set(false);
        this.resetFallback();
        void this.camera.switchFacingMode('environment');
      })
      .onEnter('DOCUMENT_BACK_CAPTURE', () => this.preview.set(null))
      .onEnter('SELFIE_PREPARATION', () => {
        this.preview.set(null);
        this.stopLiveness();
        this.livenessPrompt.set(null);
        this.livenessOutcome.set('');
        this.autoPaused.set(false);
        this.accepted = null;
        this.resetFallback();
        this.livenessKnown.set(false);
        void this.store.prepareFaceMatch();
        void this.loadSelfieMode();
        void this.camera.switchFacingMode('user');
      })
      .onEnter('DOCUMENT_CAPTURE_COMPLETED', () => this.machine.send('UPLOAD_STARTED'))
      .onEnter('RETRY_REQUIRED', () => {
        this.preview.set(null);
        this.accepted = null; // the applicant is asked to capture again
        this.resetFallback();
      })
      .onEnter('COMPLETED', () => {
        this.preview.set(null);
        this.camera.stop(); // release the camera as soon as the journey ends
        void this.store.loadResult();
        void this.store.loadEvents();
      })
      .onExit('ERROR', () => this.notice.set(null));
  }

  setVideoElement(el: HTMLVideoElement | null): void {
    this.videoElement.set(el);
  }

  /** Resume a session started earlier in this browser tab (e.g. after reload). */
  async resume(): Promise<void> {
    await this.store.loadWorkflow();
    const state = await this.store.resume();
    if (!state) return;
    this.configure(state);
    if (state.isTerminal) {
      this.machine.send('FINISH');
      return;
    }
    this.machine.send('SESSION_CREATED');
    await this.enableCamera();
  }

  /** "Start Capture": create a backend session, then request the camera. */
  async startCapture(): Promise<void> {
    if (this.state() !== 'INITIALIZING') this.machine.send('RESET');
    this.store.reset();
    this.notice.set(null);
    try {
      const state = await this.store.create();
      this.configure(state);
      this.machine.send('SESSION_CREATED');
      await this.enableCamera();
    } catch (e) {
      this.notice.set((e as ApiError).message);
    }
  }

  async enableCamera(): Promise<void> {
    const ok = await this.camera.start({ facingMode: 'environment' });
    if (!ok) {
      const denied = this.camera.status() === 'denied';
      this.machine.send({ type: denied ? 'PERMISSION_DENIED' : 'CAMERA_ERROR', message: this.camera.error() ?? undefined });
      return;
    }
    this.machine.send('PERMISSION_GRANTED');
    try {
      let s = this.store.session()!;
      if (s.status === 'CREATED') {
        const res = this.camera.resolution();
        s = await this.store.start({
          cameraCount: this.camera.devices().length,
          facingMode: this.camera.facingMode(),
          width: res?.width ?? null,
          height: res?.height ?? null,
        });
      }
      this.sync(s);
      // The overview is only meaningful once the session has started (capture is closed before that): read the server's view now.
      if (s.usesRequirements) await this.store.loadRequirements();
    } catch (e) {
      this.handleError(e);
    }
  }

  /**
   * Automated liveness check. Runs by itself while the selfie station is open: frames are sent one at a time, the server's
   * instruction is shown, and the server takes the selfie when its checks are satisfied. There is no shutter. This method
   * decides nothing and a missing or failed reply is never treated as success.
   */
  async runLiveness(): Promise<void> {
    if (this.livenessRunning() || !this.video || this.state() !== 'SELFIE_CAPTURE') return;
    const run = ++this.livenessRun;
    const current = () => run === this.livenessRun && this.state() === 'SELFIE_CAPTURE' && this.camera.isActive();
    this.livenessRunning.set(true);
    this.livenessPrompt.set(null);
    this.notice.set(null);
    try {
      let view = (await this.store.startLivenessStream()).liveness;
      const challengeId = view.challengeId;
      let sequence = view.nextSequence;
      let failures = 0;
      this.livenessView.set(view);
      while (current() && !view.outcome) {
        const started = Date.now();
        try {
          const frame = await this.camera.captureFrame(this.video!, 0.82, LIVENESS_FRAME_WIDTH); // raw, unmirrored pixels
          if (!current()) return;
          const result = await this.store.submitLivenessFrame(challengeId, sequence++, frame.blob);
          failures = 0;
          view = result.liveness;
          if (run !== this.livenessRun) return;
          this.livenessView.set(view);
          if (view.outcome) await this.finishLiveness(result);
        } catch (e) {
          const err = e instanceof ApiError ? e : null;
          if (err?.code === 'STALE_FRAME') continue;
          // A camera still warming up or a brief connection problem: try again, then give up visibly.
          const transient = !err || err.status === 0 || err.status >= 500;
          if (!transient || ++failures >= LIVENESS_MAX_FAILURES) throw e;
          await pause(LIVENESS_RETRY_MS);
        }
        await pause(Math.max(0, LIVENESS_FRAME_INTERVAL_MS - (Date.now() - started)));
      }
    } catch (e) {
      if (run !== this.livenessRun) return;
      const err = e instanceof ApiError ? e : new ApiError(0, 'UNEXPECTED', 'The check was interrupted.');
      // Whatever went wrong, the loop stops and waits for the applicant; it never restarts itself.
      this.livenessPrompt.set({ message: err.message, canRetry: err.code !== 'LIVENESS_ATTEMPTS_EXHAUSTED' });
      if (err.code === 'SESSION_CLOSED' || err.code === 'STATION_TIMED_OUT') await this.refreshAndSync();
    } finally {
      if (run === this.livenessRun) this.livenessRunning.set(false);
    }
  }

  /** Whether the selfie is taken by the liveness check or by automatic capture. Retried until the server answers. */
  private async loadSelfieMode(): Promise<void> {
    for (let attempt = 0; attempt < LIVENESS_MAX_FAILURES; attempt++) {
      const status = await this.store.loadLivenessStatus();
      if (status) {
        this.livenessEnabled.set(status.enabled === true);
        this.livenessKnown.set(true);
        return;
      }
      await pause(LIVENESS_RETRY_MS);
      if (!this.state().startsWith('SELFIE')) return;
    }
    // Still unknown: take the plain path; the server refuses a plain selfie when liveness is required.
    this.livenessKnown.set(true);
  }

  /** The thing to be captured now, in words and as the server's keys. */
  private autoTarget(): { key: string; label: string; check: { selfie: boolean; requirementKey?: string; sideKey?: string } } {
    const state = this.state();
    if (state === 'SELFIE_CAPTURE') return { key: 'SELFIE', label: 'your selfie', check: { selfie: true } };
    const t = this.store.usesRequirements() ? this.store.captureTarget() : null;
    if (t) {
      return {
        key: `${t.item.key}/${t.side.sideKey}`,
        label: `${t.side.label} of ${t.item.name}`,
        check: { selfie: false, requirementKey: t.item.key, sideKey: t.side.sideKey },
      };
    }
    const side = state === 'DOCUMENT_BACK_CAPTURE' ? 'BACK' : 'FRONT';
    return { key: side, label: `the ${side.toLowerCase()} of your document`, check: { selfie: false, sideKey: side } };
  }

  /**
   * Watches the picture, and when it is steady and usable asks the server about one frame; an accepted frame is uploaded
   * at once. It decides nothing about verification and reports success only after the upload was accepted.
   */
  async runAutoCapture(): Promise<void> {
    if (this.autoRunning() || !this.video) return;
    const o = this.autoOptions;
    const state = this.state();
    const target = this.autoTarget();
    if (this.store.usesRequirements() && state !== 'SELFIE_CAPTURE' && !this.store.captureTarget()) return;
    const run = ++this.autoRun;
    const current = () => run === this.autoRun && this.state() === state && this.camera.isActive() && this.autoTarget().key === target.key
      && (state === 'SELFIE_CAPTURE' || !this.captureTimedOut());
    const show = (phase: AutoPhase, hint = '') => this.auto.set({ phase, hint });
    this.autoRunning.set(true);
    show('detecting', `Show ${target.label}.`);
    let previous: FrameStats | null = null;
    let stable = 0;
    let started = Date.now();
    let held = false; // keeps the server's reason on screen until the picture is steady enough to ask again
    // The fallback clock belongs to the page or photo, not to this run: a refused upload does not restart it.
    if (this.waitingFor.key !== target.key) {
      this.resetFallback();
      this.waitingFor = { key: target.key, since: started };
    }
    if (this.carriedHint) {
      show('retake', this.carriedHint);
      this.carriedHint = '';
      held = true;
    }
    try {
      while (current()) {
        await pause(o.sampleMs);
        if (!current()) return;
        if (document.hidden) {
          started = this.waitingFor.since = Date.now();
          continue;
        }
        if (Date.now() - this.waitingFor.since > o.timeoutMs) {
          if (!o.manualFallback) {
            show('timeout', `${target.label} has not been captured. Check the light and position, then try again.`);
            this.autoPaused.set(true);
            return;
          }
          this.manualOffered.set(true);
        }
        const sample = this.camera.sampleFrame(this.video!);
        if (!sample) continue;
        const stats = analyseFrame(sample);
        const issue = localIssue(stats, previous);
        previous = stats;
        if (this.accepted && state !== 'SELFIE_CAPTURE') {
          if (difference(stats.signature, this.accepted) < CHANGED_ABOVE && Date.now() - started < o.rearmMs) {
            show('detecting', `Now show ${target.label}.`);
            stable = 0;
            continue;
          }
          this.accepted = null;
        }
        if (issue) {
          stable = 0;
          if (issue !== 'MOVING') held = false;
          if (!held) show(issue === 'MOVING' ? 'aligning' : 'detecting', issueMessage(issue));
          continue;
        }
        if (++stable < o.stableSamples) {
          if (!held) show('aligning', 'Hold still.');
          continue;
        }
        stable = 0;
        show('checking', 'Checking the picture…');
        try {
          const frame = await this.camera.captureFrame(this.video!);
          if (!current()) return;
          const result = await this.store.captureCheck(target.check, frame.blob);
          if (!current()) return;
          if (!result.ready) {
            held = true;
            show('retake', issueMessage(result.issues[0] ?? ''));
            await pause(o.retryMs);
            continue;
          }
          show('capturing', `Saving ${target.label}…`);
          await this.uploadFrame(frame, target.label, stats.signature);
          return;
        } catch (e) {
          const err = e instanceof ApiError ? e : null;
          if (err && (err.status === 409 || err.status === 401 || err.status === 404)) {
            await this.refreshAndSync(); // the session moved on; the server's view wins
            return;
          }
          held = true;
          show('technical', err && err.status !== 0 && err.status < 500 ? err.message : 'The checking service is not available. Trying again…');
          await pause(o.unavailableMs);
        }
      }
    } finally {
      if (run === this.autoRun) this.autoRunning.set(false);
    }
  }

  /**
   * The manual shutter. The frame goes through the same checks as an automatic one. If the only trouble is that a document
   * cannot be read, it is sent anyway and the server makes sure a person looks at it.
   */
  async captureManually(): Promise<void> {
    const state = this.state();
    if (!this.manualOffered() || this.autoPaused() || this.uploading() || !this.video || !CAPTURE_STATES.has(state)) return;
    const target = this.autoTarget();
    const same = () => this.state() === state && this.camera.isActive() && this.autoTarget().key === target.key;
    this.autoRun++; // an automatic check still in flight is dropped, so one frame at most is uploaded
    this.autoRunning.set(false);
    this.autoPaused.set(true);
    try {
      const sample = this.camera.sampleFrame(this.video);
      if (!sample) return;
      const stats = analyseFrame(sample);
      const issue = localIssue(stats, stats); // the applicant chose the moment: no steadiness wait, the same picture checks
      if (issue) {
        this.carriedHint = issueMessage(issue);
        return;
      }
      this.auto.set({ phase: 'checking', hint: 'Checking the picture…' });
      const frame = await this.camera.captureFrame(this.video);
      if (!same()) return;
      const result = await this.store.captureCheck(target.check, frame.blob);
      if (!same()) return;
      const unreadable = !target.check.selfie && result.issues.length > 0 && result.issues.every((i) => UNREADABLE.has(i));
      if (!result.ready && !unreadable) {
        this.carriedHint = issueMessage(result.issues[0] ?? '');
        return;
      }
      this.auto.set({ phase: 'capturing', hint: `Saving ${target.label}…` });
      await this.uploadFrame(frame, target.label, stats.signature, 'MANUAL_FALLBACK');
    } catch (e) {
      const err = e instanceof ApiError ? e : null;
      if (err && (err.status === 409 || err.status === 401 || err.status === 404)) await this.refreshAndSync();
      else this.carriedHint = 'The checking service is not available. Please try again.';
    } finally {
      this.autoPaused.set(false);
    }
  }

  /**
   * "Ask a person" during document capture: the current picture is sent as it is, with no local or reading check. The server
   * stores it, reads nothing from it and sends the case to review; it can never pass automatically.
   */
  async askPersonForDocument(): Promise<void> {
    const state = this.state();
    if (state === 'SELFIE_CAPTURE' || !CAPTURE_STATES.has(state) || this.uploading() || !this.video) return;
    const target = this.autoTarget();
    this.autoRun++; // an automatic check still in flight is dropped, so one frame at most is uploaded
    this.autoRunning.set(false);
    this.autoPaused.set(true);
    try {
      this.auto.set({ phase: 'capturing', hint: 'Sending your photo to a person…' });
      const sample = this.camera.sampleFrame(this.video);
      const frame = await this.camera.captureFrame(this.video);
      if (this.state() !== state) return;
      this.notice.set(null);
      await this.uploadFrame(frame, target.label, sample ? analyseFrame(sample).signature : [], 'ASSISTED_REVIEW');
      if (this.lastCaptured() === target.label) this.notice.set('A person will check your document.');
    } catch (e) {
      this.carriedHint = (e as Error).message;
    } finally {
      this.autoPaused.set(false);
    }
  }

  private resetFallback(): void {
    this.waitingFor = { key: '', since: 0 };
    this.manualOffered.set(false);
  }

  private async uploadFrame(frame: CapturedFrame, label: string, signature: number[], method?: CaptureMethod): Promise<void> {
    this.preview.set(frame);
    this.machine.send('FRAME_CAPTURED');
    this.uploadAccepted = false;
    this.accepted = signature;
    this.uploadMethod = method;
    try {
      await this.confirm();
    } finally {
      this.uploadMethod = undefined;
    }
    if (this.uploadAccepted) {
      this.lastCaptured.set(label);
      this.resetFallback();
      return;
    }
    this.accepted = null;
    // The upload did not go through and the journey is still holding the frame: drop it and look again.
    if (PREVIEW_STATES.has(this.state())) this.retake();
    await pause(this.autoOptions.retryMs);
  }

  /** After automatic capture gave up. */
  retryAutoCapture(): void {
    this.resetFallback();
    this.accepted = null;
    this.autoPaused.set(false);
  }

  private stopAutoCapture(): void {
    this.autoRun++;
    this.autoRunning.set(false);
    this.autoPaused.set(false);
    this.accepted = null;
    this.lastCaptured.set(null);
    this.resetFallback();
  }

  /** Start another attempt after the applicant asked for it. */
  retryLiveness(): void {
    this.livenessPrompt.set(null);
  }

  /** For an applicant who cannot do the actions: one photo, sent to a person. It is not a failure and not a pass. */
  async requestAssistedReview(): Promise<void> {
    if (!this.video || this.state() !== 'SELFIE_CAPTURE' || this.uploading()) return;
    const liveness = this.livenessEnabled();
    this.stopLiveness();
    this.autoRun++;
    this.autoRunning.set(false);
    this.autoPaused.set(true);
    if (liveness) this.livenessPrompt.set({ message: 'Sending your photo to a reviewer…', canRetry: false });
    else this.auto.set({ phase: 'capturing', hint: 'Sending your photo to a reviewer…' });
    this.uploading.set(true);
    try {
      const frame = await this.camera.captureFrame(this.video, 0.9, LIVENESS_FRAME_WIDTH);
      await this.finishLiveness(await this.store.requestAssistedReview(frame.blob));
    } catch (e) {
      if (liveness) this.livenessPrompt.set({ message: (e as Error).message, canRetry: true });
      else this.carriedHint = (e as Error).message;
    } finally {
      this.uploading.set(false);
      this.autoPaused.set(false);
    }
  }

  private async finishLiveness(result: LivenessStreamResult): Promise<void> {
    const { liveness, session } = result;
    if (!session) return;
    const moved = session.currentStation !== 'SELFIE_CAPTURE' || session.isTerminal;
    if (!moved) {
      this.livenessPrompt.set({ message: liveness.message ?? 'Please try again.', canRetry: liveness.canRetry });
      return;
    }
    this.notice.set(null);
    this.livenessPrompt.set(null);
    this.livenessView.set(null);
    this.livenessOutcome.set(liveness.message ?? '');
    void this.store.loadLivenessStatus();
    this.machine.send('FRAME_CAPTURED');
    this.machine.send('CONFIRM');
    await this.presentProcessing(session);
  }

  private stopLiveness(): void {
    this.livenessRun++;
    this.livenessRunning.set(false);
    this.livenessView.set(null);
  }

  async capture(): Promise<void> {
    if (this.livenessEnabled() && this.state() === 'SELFIE_CAPTURE') return; // automatic: there is nothing to press
    if (!this.isCapturing() || !this.video) return;
    try {
      const frame = await this.camera.captureFrame(this.video);
      this.preview.set(frame);
      this.machine.send('FRAME_CAPTURED');
    } catch (e) {
      this.notice.set((e as Error).message);
    }
  }

  retake(): void {
    this.preview.set(null);
    this.machine.send('RETAKE');
  }

  /** "Use this photo": upload the previewed frame; the backend decides what happens next. */
  async confirm(): Promise<void> {
    const frame = this.preview();
    const current = this.state();
    if (!frame || !PREVIEW_STATES.has(current) || this.uploading()) return;
    if (this.store.usesRequirements() && current === 'DOCUMENT_FRONT_PREVIEW') {
      await this.confirmRequirement(frame);
      return;
    }
    const type: EvidenceType =
      current === 'DOCUMENT_FRONT_PREVIEW' ? 'DOCUMENT_FRONT' : current === 'DOCUMENT_BACK_PREVIEW' ? 'DOCUMENT_BACK' : 'SELFIE';

    // Front side with a back side still required: upload and wait for the backend to ask for the back.
    const intermediate = current === 'DOCUMENT_FRONT_PREVIEW' && this.machine.context.requireBackSide;
    if (!intermediate) this.machine.send('CONFIRM');

    this.uploading.set(true);
    try {
      const state = await this.store.capture(type, frame.blob, this.uploadMethod);
      this.uploadAccepted = true;
      // The server may stop asking for a back once it has read the front (a PAN card): follow it past the document step.
      const backWaived = intermediate && !state.isTerminal && state.currentStation !== 'DOCUMENT_CAPTURE';
      if (backWaived) {
        this.machine.configure({ requireBackSide: false });
        this.machine.send('CONFIRM');
      }
      if (!intermediate || backWaived) await this.presentProcessing(state);
      else this.sync(state);
    } catch (e) {
      this.handleError(e);
    } finally {
      this.uploading.set(false);
    }
  }

  /**
   * Requirement session: upload the previewed frame to the side the server expects. The server answers with the new
   * progress; if documents are complete (or verification ran) the camera follows the station, otherwise it returns to
   * capture for the next side the server asks for.
   */
  private async confirmRequirement(frame: CapturedFrame): Promise<void> {
    const target = this.store.captureTarget();
    if (!target) {
      this.notice.set('This document cannot be captured right now.');
      return;
    }
    this.uploading.set(true);
    try {
      const state = await this.store.captureRequirement(target, frame.blob, this.uploadMethod);
      this.uploadAccepted = true;
      const finished = state.currentStation !== 'DOCUMENT_CAPTURE' || state.isTerminal || this.store.retryScheduled() || state.processingPending;
      if (finished) {
        this.machine.send('CONFIRM');
        await this.presentProcessing(state);
      } else {
        this.preview.set(null);
        this.machine.send('RETAKE');
      }
    } catch (e) {
      const err = e instanceof ApiError ? e : new ApiError(0, 'UNEXPECTED', (e as Error)?.message ?? 'Unexpected error');
      if (err.status === 409) {
        // The server refused (order, attempts, stale view, alternative chosen elsewhere): show its message, re-read its view, go back to capture.
        this.notice.set(err.message);
        await this.store.loadRequirements();
        this.preview.set(null);
        this.machine.send('RETAKE');
      } else {
        this.handleError(e);
      }
    } finally {
      this.uploading.set(false);
    }
  }

  /**
   * Applicant explicitly skips an optional requirement. The server validates and decides; nothing is marked locally.
   * If the skip settles the station the camera follows it exactly like a final capture.
   */
  async skipRequirement(requirementKey: string): Promise<boolean> {
    if (this.uploading()) return false;
    this.uploading.set(true);
    try {
      const state = await this.store.skipRequirement(requirementKey);
      this.notice.set(null);
      const finished = state.currentStation !== 'DOCUMENT_CAPTURE' || state.isTerminal || this.store.retryScheduled() || state.processingPending;
      if (finished) {
        if (this.state() === 'DOCUMENT_FRONT_CAPTURE') this.machine.send('FRAME_CAPTURED');
        this.machine.send('CONFIRM');
        await this.presentProcessing(state);
      }
      return true;
    } catch (e) {
      const err = e instanceof ApiError ? e : new ApiError(0, 'UNEXPECTED', (e as Error)?.message ?? 'Unexpected error');
      if (err.status === 409 || err.status === 400) {
        this.notice.set(err.message);
        await this.store.loadRequirements();
      } else {
        this.handleError(e);
      }
      return false;
    } finally {
      this.uploading.set(false);
    }
  }

  /** Applicant picks another capturable side (an alternative document, or a recapture). The server revalidates on upload. */
  chooseTarget(requirementKey: string, sideKey: string): void {
    this.store.select(requirementKey, sideKey);
    this.notice.set(null);
    this.accepted = null; // an explicit choice, possibly to take the same page again
    this.autoPaused.set(false);
    if (this.state() === 'DOCUMENT_FRONT_PREVIEW') this.retake();
  }

  /** Retry after a failed verification, a processing outage or a camera error. */
  async retry(): Promise<void> {
    const s = this.store.session();
    if (this.state() === 'ERROR') {
      this.machine.send('RECOVER');
      await this.enableCamera();
      return;
    }
    if (this.state() !== 'RETRY_REQUIRED' || !s) return;
    if (s.processingPending) {
      this.machine.configure({ pendingProcessing: s.currentStation === 'DOCUMENT_VERIFICATION' ? 'DOCUMENT' : 'BIOMETRIC' });
      this.machine.send('RESUME_PROCESSING');
      try {
        await this.presentProcessing(await this.store.retryProcessing());
      } catch (e) {
        this.handleError(e);
      }
      return;
    }
    if (!this.camera.isActive()) {
      const ok = await this.camera.start({ facingMode: s.expectedCapture === 'SELFIE' ? 'user' : 'environment' });
      if (!ok) {
        this.machine.send({ type: 'CAMERA_ERROR', message: this.camera.error() ?? undefined });
        return;
      }
    }
    this.store.retryScheduled.set(false);
    this.sync(s);
  }

  /** Skip the preparation countdown. */
  ready(): void {
    this.machine.send('READY');
  }

  async cancel(): Promise<void> {
    if (!this.store.session() || this.store.session()!.isTerminal) return;
    try {
      const s = await this.store.cancel('Cancelled by the applicant');
      this.sync(s);
    } catch (e) {
      this.handleError(e);
    }
  }

  async switchCamera(deviceId: string): Promise<void> {
    await this.camera.switchDevice(deviceId);
  }

  /** Back to the start screen for a brand-new session. */
  newSession(): void {
    this.stopLiveness();
    this.stopAutoCapture();
    this.livenessPrompt.set(null);
    this.livenessOutcome.set('');
    this.camera.stop();
    this.preview.set(null);
    this.infoRequest.set(null);
    this.store.reset();
    this.machine.send('RESET');
  }

  /** A reviewer reopened the session: restart the camera at the station the backend expects. */
  async continueAfterInfoRequest(): Promise<void> {
    const s = this.store.session();
    if (!s || s.isTerminal) return;
    this.infoRequest.set(null);
    this.store.result.set(null);
    this.preview.set(null);
    this.machine.send('RESET');
    this.configure(s);
    this.machine.send('SESSION_CREATED');
    await this.enableCamera();
  }

  /**
   * Periodic, quiet re-read of the authoritative backend state. Picks up changes the applicant did not cause:
   * expiry of an idle session, a reviewer's decision, or a request for more information.
   */
  async watch(): Promise<void> {
    const before = this.store.session();
    if (!before || this.watching || this.store.busy() || this.uploading() || this.isProcessing()) return;
    const awaitingReview = before.isTerminal && before.reviewStatus === 'PENDING';
    if (before.isTerminal && !awaitingReview) return; // nothing can change any more
    this.watching = true;
    try {
      const next = await this.store.poll();
      if (!next) return;
      if (!before.isTerminal && next.isTerminal) {
        this.sync(next); // e.g. expired while idle -> COMPLETED veil, camera released
      } else if (before.isTerminal && !next.isTerminal) {
        this.infoRequest.set(next.statusMessage ?? 'A reviewer requested additional information.');
        this.store.result.set(null); // the earlier result no longer applies
      } else if (before.isTerminal && next.outcome !== before.outcome) {
        await this.store.loadResult(); // review decided
        void this.store.loadEvents();
      }
    } finally {
      this.watching = false;
    }
  }

  ngOnDestroy(): void {
    this.livenessRun++;
    this.autoRun++;
    clearInterval(this.watchTimer);
    this.unsubscribe();
    this.machine.dispose();
    this.camera.stop();
  }

  // internals

  private configure(state: SessionState): void {
    this.machine.configure(requirementsFromStations(state.stations));
    if (state.usesRequirements) {
      // The back side of a document is one of the server's requirement sides, not a station flag: the server decides when capture is complete.
      this.machine.configure({ requireBackSide: false });
    }
    this.context.set({ ...this.machine.context });
  }

  /** Applies the authoritative backend state to the local machine. */
  private sync(state: SessionState): void {
    const event = deriveSyncEvent(state, this.store.retryScheduled());
    if (event) this.machine.send(event);
    if (state.processingPending) {
      this.machine.configure({ pendingProcessing: state.currentStation === 'DOCUMENT_VERIFICATION' ? 'DOCUMENT' : 'BIOMETRIC' });
    }
  }

  /**
   * The backend runs the verification stations synchronously during the upload. This walks the
   * camera states through the operations that actually ran, then applies the final state.
   */
  private async presentProcessing(state: SessionState): Promise<void> {
    const failedHere = this.store.retryScheduled() || state.processingPending;
    if (!failedHere) {
      if (this.state() === 'OCR_PROCESSING') {
        this.machine.send('STEP');
        await pause(700);
      }
      if (this.state() === 'FACE_MATCHING' && this.machine.context.livenessEnabled) {
        this.machine.send('STEP');
        await pause(700);
      }
      if (this.state() === 'FACE_MATCHING' || this.state() === 'LIVENESS_CHECK') {
        this.machine.send('PROCESSING_DONE');
        await pause(500);
      }
    }
    this.sync(state);
  }

  private async refreshAndSync(): Promise<void> {
    try {
      this.sync(await this.store.refresh());
    } catch (e) {
      this.handleError(e);
    }
  }

  private handleError(e: unknown): void {
    const err = e instanceof ApiError ? e : new ApiError(0, 'UNEXPECTED', (e as Error)?.message ?? 'Unexpected error');
    this.notice.set(err.message);
    if (err.status === 400) {
      // Invalid image: go back to the capture step.
      this.machine.send({ type: 'UPLOAD_REJECTED', message: err.message });
    } else if (err.status === 409) {
      // Workflow moved on (e.g. timeout): the backend state wins.
      void this.refreshAndSync();
      void this.store.loadRequirements();
    } else if (err.status === 503 || err.status === 0) {
      this.machine.send({ type: 'PROCESSING_PENDING', message: err.message });
      if (!PROCESSING_STATES.has(this.state()) && this.state() !== 'RETRY_REQUIRED') {
        this.machine.send({ type: 'CAMERA_ERROR', message: err.message });
      }
    } else {
      this.machine.send({ type: 'CAMERA_ERROR', message: err.message });
    }
  }
}
