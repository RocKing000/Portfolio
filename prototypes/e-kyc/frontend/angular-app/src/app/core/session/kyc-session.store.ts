import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { KycApiService, WorkflowApiService } from '../api/api.services';
import {
  CaptureCheck,
  CaptureCheckTarget,
  CaptureMethod,
  ActiveWorkflow,
  ApiError,
  EvidenceType,
  IdentityPageResponse,
  KycResult,
  LivenessStatus,
  LivenessStreamResult,
  RequirementItem,
  RequirementSide,
  RequirementsOverview,
  STATION_ORDER,
  SessionEvent,
  SessionState,
  StartSessionRequest,
  StationKey,
  StationStatus,
} from '../models/api.models';
import { SessionTokenProvider } from './session-token.provider';
import { describeIdentityResult } from './identity-document';

/** The one requirement of an identified (routed) workflow. */
const IDENTITY_REQUIREMENT_KEY = 'IDENTITY_DOCUMENT';

/** 409 answers about the request itself: nothing was applied, and the applicant is told where they stand rather than retried. */
const IDENTITY_CONFLICTS = ['CONCURRENT_UPDATE', 'ROUTE_CHANGED_DURING_IDENTIFICATION', 'IDEMPOTENCY_KEY_REUSED'];

/** What the metro navigator renders for one station. */
export interface JourneyStation {
  key: StationKey;
  sequence: number;
  title: string;
  status: StationStatus;
  isEnabled: boolean;
  message: string | null;
}

/**
 * Applicant session state. The backend is authoritative: every command returns the full
 * session state, which replaces the local copy.
 */
@Injectable({ providedIn: 'root' })
export class KycSessionStore {
  private readonly api = inject(KycApiService);
  private readonly workflowApi = inject(WorkflowApiService);
  private readonly tokens = inject(SessionTokenProvider);

  readonly session = signal<SessionState | null>(null);
  readonly workflow = signal<ActiveWorkflow | null>(null);
  readonly result = signal<KycResult | null>(null);
  readonly events = signal<SessionEvent[]>([]);
  readonly busy = signal(false);
  readonly error = signal<ApiError | null>(null);
  /** True when the most recent backend response scheduled a re-capture (verification failed). */
  readonly retryScheduled = signal(false);

  // Phase 5 stage 4: requirement-driven capture. Everything below is the server's computation; nothing is decided here.
  readonly requirements = signal<RequirementsOverview | null>(null);
  /** Applicant's explicit choice (an alternative, or a recapture). Cleared after every server response. */
  readonly selected = signal<{ requirementKey: string; sideKey: string } | null>(null);
  readonly usesRequirements = computed(() => this.session()?.usesRequirements === true);

  /**
   * The documents to choose between, when the whole journey is "any one of these" and nothing has been captured yet; otherwise
   * empty. While it is not empty no capture has a target, so the camera takes nothing before the applicant has chosen.
   */
  readonly documentChoices = computed<RequirementItem[]>(() => {
    const o = this.requirements();
    if (!o || !o.captureOpen || this.selected() || o.requirements.length < 2) return [];
    const group = o.requirements[0].alternativeGroup;
    const open = !!group && o.requirements.every((r) => r.alternativeGroup === group && r.isRequired && r.state === 'NOT_STARTED');
    return open ? o.requirements : [];
  });

  /** The side the next capture will go to: the applicant's choice if the server allows it, otherwise the server's next action. */
  readonly captureTarget = computed<{ item: RequirementItem; side: RequirementSide } | null>(() => {
    const o = this.requirements();
    if (!o || !o.captureOpen || this.documentChoices().length) return null;
    const pick = this.selected();
    const key = pick?.requirementKey ?? o.next?.requirementKey;
    const sideKey = pick?.sideKey ?? o.next?.sideKey;
    const item = o.requirements.find((r) => r.key === key);
    const side = item?.sides.find((s) => s.sideKey === sideKey);
    return item && side && side.canCapture ? { item, side } : null;
  });

  readonly hasSession = computed(() => this.session() !== null);
  readonly reference = computed(() => this.session()?.reference ?? null);
  readonly currentStation = computed(() => this.session()?.currentStation ?? null);

  readonly stations = computed<JourneyStation[]>(() => {
    const s = this.session();
    if (s) {
      return s.stations.map((st) => ({
        key: st.key,
        sequence: st.sequence,
        title: st.title,
        status: st.status,
        isEnabled: st.isEnabled,
        message: st.message,
      }));
    }
    const wf = this.workflow();
    if (wf) {
      return wf.stations.map((st) => ({
        key: st.key,
        sequence: st.sequence,
        title: st.title,
        status: (st.isEnabled ? 'PENDING' : 'SKIPPED') as StationStatus,
        isEnabled: st.isEnabled,
        message: null,
      }));
    }
    return STATION_ORDER.map((key, i) => ({
      key,
      sequence: i + 1,
      title: key.split('_').map((w) => w[0] + w.slice(1).toLowerCase()).join(' '),
      status: 'PENDING' as StationStatus,
      isEnabled: true,
      message: null,
    }));
  });

  async loadWorkflow(): Promise<void> {
    try {
      this.workflow.set(await firstValueFrom(this.workflowApi.getActivePublic()));
    } catch (e) {
      this.error.set(e as ApiError);
    }
  }

  async create(): Promise<SessionState> {
    return this.run(async () => {
      const res = await firstValueFrom(this.api.createSession());
      this.tokens.set(res.session.id, res.accessToken);
      this.result.set(null);
      this.events.set([]);
      this.apply(res.session);
      return res.session;
    });
  }

  /** Restores a session from this tab (after a reload). Returns null when nothing can be resumed. */
  async resume(): Promise<SessionState | null> {
    const stored = this.tokens.stored;
    if (!stored) return null;
    try {
      const state = await firstValueFrom(this.api.getSession(stored.id));
      this.apply(state);
      return state;
    } catch {
      this.tokens.clear();
      return null;
    }
  }

  start(request: StartSessionRequest): Promise<SessionState> {
    return this.command((id) => this.api.startSession(id, request));
  }

  capture(type: EvidenceType, image: Blob, captureMethod?: CaptureMethod): Promise<SessionState> {
    return this.command((id) => this.api.capture(id, type, image, captureMethod));
  }

  async loadRequirements(): Promise<RequirementsOverview | null> {
    const id = this.session()?.id;
    if (!id || !this.usesRequirements()) return null;
    try {
      const overview = await firstValueFrom(this.api.requirements(id));
      if (this.session()?.id === id) this.requirements.set(overview);
      return overview;
    } catch {
      return null;
    }
  }

  select(requirementKey: string, sideKey: string): void {
    this.selected.set({ requirementKey, sideKey });
  }

  /** Keys of page submissions whose answer never arrived: sending the same image again must not create a second page. */
  private readonly unanswered = new WeakMap<Blob, string>();

  /** Uploads one side. The attempt counter comes from the server's last overview; a stale value is rejected by the server. */
  captureRequirement(target: { item: RequirementItem; side: RequirementSide }, image: Blob, captureMethod?: CaptureMethod): Promise<SessionState> {
    const id = this.session()?.id;
    if (!id) throw new ApiError(0, 'NO_SESSION', 'No active session.');
    if (target.item.key === IDENTITY_REQUIREMENT_KEY) return this.submitIdentityPage(id, target, image);
    return this.run(async () => {
      const result = await firstValueFrom(
        this.api.captureRequirement(id, target.item.key, target.side.sideKey, target.side.attemptsUsed, image, captureMethod));
      this.selected.set(null);
      this.requirements.set(result.requirements);
      this.apply(result.session);
      return result.session;
    });
  }

  /**
   * Identified journey. The server decides what the page is; nothing here picks or shows a document type to choose from.
   * A refusal or a technical failure is raised as an error carrying the distinct wording, and the progress changes only
   * from the server's answer. Each attempt gets its own idempotency key, so a transport retry of the SAME attempt is safe.
   */
  private submitIdentityPage(id: string, target: { item: RequirementItem; side: RequirementSide }, image: Blob): Promise<SessionState> {
    // The first side is always the primary page, also when a reviewer asks for the whole document again.
    const kind = target.side.sequence <= 1 ? 'primary' : 'additional';
    const key = this.unanswered.get(image) ?? crypto.randomUUID().replace(/-/g, '');
    return this.run(async () => {
      let result: IdentityPageResponse;
      try {
        result = await firstValueFrom(this.api.identityPage(id, kind, image, key));
      } catch (e) {
        if (e instanceof ApiError && e.status === 0) this.unanswered.set(image, key);
        else this.unanswered.delete(image);
        if (e instanceof ApiError && e.status === 409) {
          await this.loadRequirements();
          if (IDENTITY_CONFLICTS.includes(e.code)) {
            throw new ApiError(409, e.code, 'This page was not used because the document changed at the same time. Check which page is needed and send it again.');
          }
        }
        if (e instanceof ApiError && e.status === 503) {
          const view = describeIdentityResult({ status: 'TECHNICAL_FAILURE', code: e.code, documentType: null, missingPages: [], retryable: true, replayed: false });
          throw new ApiError(503, e.code, view.message);
        }
        throw e;
      }
      this.unanswered.delete(image);
      this.selected.set(null);
      await this.loadRequirements();
      this.apply(result.session);
      if (result.status === 'REFUSED') {
        // Raised as a 409 so the camera shows the message and returns to capture, exactly as for any refused page.
        // For a later page the server permits only the document already chosen, so "not accepted" there means "not this document".
        const code = kind === 'additional' && result.code === 'NOT_ACCEPTED_BY_WORKFLOW' ? 'PAGE_TYPE_MISMATCH' : result.code;
        throw new ApiError(409, result.code, describeIdentityResult({ ...result, code }).message);
      }
      return result.session;
    });
  }

  /** Automatic capture's frame check. Changes no session state and does not mark the store busy. */
  captureCheck(target: CaptureCheckTarget, image: Blob): Promise<CaptureCheck> {
    const id = this.session()?.id;
    if (!id) return Promise.reject(new ApiError(0, 'NO_SESSION', 'No active session.'));
    return firstValueFrom(this.api.captureCheck(id, target, image));
  }

  /** Skips an optional requirement. Progress changes only from the server's answer. */
  skipRequirement(requirementKey: string): Promise<SessionState> {
    const id = this.session()?.id;
    if (!id) throw new ApiError(0, 'NO_SESSION', 'No active session.');
    return this.run(async () => {
      const result = await firstValueFrom(this.api.skipRequirement(id, requirementKey));
      this.selected.set(null);
      this.requirements.set(result.requirements);
      this.apply(result.session);
      return result.session;
    });
  }

  // Phase 3 liveness. The server issues the challenge and decides; this store only relays and displays.
  /** Last liveness status from the backend (display only). */
  readonly liveness = signal<LivenessStatus | null>(null);

  /** A head start only: the server compares at submission whether or not this succeeds. */
  async prepareFaceMatch(): Promise<void> {
    const id = this.session()?.id;
    if (!id) return;
    try {
      await firstValueFrom(this.api.faceMatchPrepare(id));
    } catch {
      // Nothing to show: the comparison measures the documents itself if this did not.
    }
  }

  async loadLivenessStatus(): Promise<LivenessStatus | null> {
    const id = this.session()?.id;
    if (!id) return null;
    try {
      const s = await firstValueFrom(this.api.livenessStatus(id));
      this.liveness.set(s);
      return s;
    } catch {
      return null;
    }
  }

  // Frames are sent without the busy flag: they run continuously and must not disable the rest of the screen.
  async startLivenessStream(): Promise<LivenessStreamResult> {
    return this.streamed(await firstValueFrom(this.api.livenessStreamStart(this.sessionId())));
  }

  async submitLivenessFrame(challengeId: string, sequence: number, frame: Blob): Promise<LivenessStreamResult> {
    return this.streamed(await firstValueFrom(this.api.livenessStreamFrame(this.sessionId(), challengeId, sequence, frame)));
  }

  async requestAssistedReview(frame: Blob): Promise<LivenessStreamResult> {
    return this.streamed(await firstValueFrom(this.api.livenessAssist(this.sessionId(), frame)));
  }

  private sessionId(): string {
    const id = this.session()?.id;
    if (!id) throw new ApiError(0, 'NO_SESSION', 'No active session.');
    return id;
  }

  private streamed(result: LivenessStreamResult): LivenessStreamResult {
    // A reply that arrives after the applicant moved to another session is not applied to it.
    if (result.session && result.session.id === this.session()?.id) this.apply(result.session);
    return result;
  }

  retryProcessing(): Promise<SessionState> {
    return this.command((id) => this.api.retryProcessing(id));
  }

  cancel(reason?: string): Promise<SessionState> {
    return this.command((id) => this.api.cancel(id, reason));
  }

  refresh(): Promise<SessionState> {
    return this.command((id) => this.api.getSession(id));
  }

  /**
   * Quiet status check used by the journey's watcher (no busy flag, errors ignored). Returns the new state,
   * or null when it could not be read.
   */
  async poll(): Promise<SessionState | null> {
    const id = this.session()?.id;
    if (!id) return null;
    try {
      const state = await firstValueFrom(this.api.getSession(id));
      if (this.session()?.id !== id) return null; // session changed meanwhile
      this.apply(state);
      return state;
    } catch {
      return null;
    }
  }

  async loadResult(): Promise<void> {
    const id = this.session()?.id;
    if (!id) return;
    try {
      this.result.set(await firstValueFrom(this.api.getResult(id)));
    } catch (e) {
      this.error.set(e as ApiError);
    }
  }

  async loadEvents(): Promise<void> {
    const id = this.session()?.id;
    if (!id) return;
    try {
      this.events.set(await firstValueFrom(this.api.getEvents(id)));
    } catch {
      /* non-critical */
    }
  }

  reset(): void {
    this.tokens.clear();
    this.session.set(null);
    this.result.set(null);
    this.events.set([]);
    this.error.set(null);
    this.retryScheduled.set(false);
    this.liveness.set(null);
    this.requirements.set(null);
    this.selected.set(null);
  }

  clearError(): void {
    this.error.set(null);
  }

  private async command(call: (id: string) => import('rxjs').Observable<SessionState>): Promise<SessionState> {
    const id = this.session()?.id;
    if (!id) throw new ApiError(0, 'NO_SESSION', 'No active session.');
    return this.run(async () => {
      const state = await firstValueFrom(call(id));
      this.apply(state);
      return state;
    });
  }

  private async run<T>(fn: () => Promise<T>): Promise<T> {
    this.busy.set(true);
    this.error.set(null);
    try {
      return await fn();
    } catch (e) {
      const err = e instanceof ApiError ? e : new ApiError(0, 'UNEXPECTED', (e as Error)?.message ?? 'Unexpected error');
      this.error.set(err);
      throw err;
    } finally {
      this.busy.set(false);
    }
  }

  private apply(next: SessionState): void {
    const prev = this.session();
    const retries = (s: SessionState | null) =>
      (s?.stations ?? [])
        .filter((st) => st.key === 'DOCUMENT_VERIFICATION' || st.key === 'BIOMETRIC_VERIFICATION')
        .reduce((n, st) => n + st.retriesUsed, 0);
    this.retryScheduled.set(prev !== null && prev.id === next.id && retries(next) > retries(prev));
    this.session.set(next);
  }
}
