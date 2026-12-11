import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { KycJourneyController } from '../../core/camera/kyc-journey.controller';
import { IconComponent } from '../../shared/components/icon.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';

/** Current station: name, configured instructions, live guidance, status and warnings. */
@Component({
  selector: 'app-current-step-panel',
  imports: [IconComponent, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card panel" aria-labelledby="step-title">
      <div class="head">
        <span class="eyebrow">{{ stepLabel() }}</span>
        @if (station(); as st) { <app-status-badge [status]="st.status" /> }
      </div>
      <h2 id="step-title">{{ station()?.title ?? 'Ready when you are' }}</h2>
      <p class="instructions">{{ station()?.instructions ?? 'Press Start Capture to open your camera and begin the guided verification journey.' }}</p>

      @if (ctrl.guidance().tips.length) {
        <ul class="tips">
          @for (tip of ctrl.guidance().tips; track $index) {
            <li><app-icon name="check" [size]="14" [stroke]="3" />{{ tip }}</li>
          }
        </ul>
      }

      @if (ctrl.livenessEnabled() && ctrl.store.liveness(); as lv) {
        <!-- Three separate facts that must never be read as one: movement seen, liveness decided by the server, identity not checked. -->
        <dl class="liveness" data-testid="liveness-status" aria-label="Liveness check">
          <div><dt>Requested actions</dt><dd>{{ lv.outcome === null ? '-' : lv.challengeCompleted ? 'Seen' : 'Not seen' }}</dd></div>
          <div><dt>Liveness</dt><dd data-testid="liveness-outcome">{{ outcomeLabel(lv.outcome) }}</dd></div>
          <div><dt>Identity match</dt><dd>Not performed</dd></div>
          @if (lv.outcome !== null && lv.message) { <p class="lv-msg">{{ lv.message }}</p> }
          @if (lv.attemptsUsed > 0) { <p class="lv-msg">Attempt {{ lv.attemptsUsed }} of {{ lv.maxAttempts }}</p> }
        </dl>
      }

      <div class="status-row">
        <span class="eyebrow">Status</span>
        <span class="state" [attr.data-processing]="ctrl.isProcessing()">
          @if (ctrl.isProcessing()) { <span class="spinner"></span> }
          {{ stateLabel() }}
        </span>
      </div>

      @if (remaining(); as r) {
        <div class="status-row">
          <span class="eyebrow">Time remaining</span>
          <span class="mono" [class.low]="r.low">{{ r.text }}</span>
        </div>
      }
      @if (retryInfo(); as info) {
        <div class="alert alert-warning"><app-icon name="refresh" [size]="16" />{{ info }}</div>
      }
      @if (ctrl.notice(); as notice) {
        <div class="alert alert-danger" role="alert"><app-icon name="alert" [size]="16" />{{ notice }}</div>
      }
      @if (session()?.manualReviewRequired && !session()?.isTerminal) {
        <div class="alert alert-warning"><app-icon name="info" [size]="16" />A check has been flagged for manual review. You can continue.</div>
      }

      @if (session() && !session()!.isTerminal) {
        <button type="button" class="btn btn-danger-ghost btn-sm cancel" (click)="ctrl.cancel()">Cancel session</button>
      }
    </section>
  `,
  styles: `
    .panel { padding: 18px; display: flex; flex-direction: column; gap: 12px; }
    .head { display: flex; justify-content: space-between; align-items: center; }
    h2 { font-size: 20px; }
    .instructions { margin: 0; color: var(--c-text-2); }
    .tips { margin: 0; padding: 0; list-style: none; display: flex; flex-direction: column; gap: 6px; font-size: 13px; color: var(--c-text-2); }
    .tips li { display: flex; gap: 8px; align-items: flex-start; }
    .tips app-icon { color: var(--c-success); margin-top: 3px; }
    .status-row { display: flex; justify-content: space-between; align-items: center; padding-top: 10px; border-top: 1px solid var(--c-border); }
    .state { display: inline-flex; gap: 8px; align-items: center; font-weight: 600; font-size: 13px; }
    .state[data-processing='true'] { color: var(--c-primary); }
    .low { color: var(--c-danger); font-weight: 700; }
    .cancel { align-self: flex-start; }
    .liveness { margin: 0; display: flex; flex-direction: column; gap: 6px; font-size: 13px; border: 1px solid var(--c-border); border-radius: 8px; padding: 10px 12px; }
    .liveness > div { display: flex; justify-content: space-between; gap: 12px; }
    .liveness dt { color: var(--c-text-2); }
    .liveness dd { margin: 0; font-weight: 600; }
    .lv-msg { margin: 0; color: var(--c-text-2); }
  `,
})
export class CurrentStepPanelComponent {
  readonly ctrl = inject(KycJourneyController);
  readonly session = this.ctrl.store.session;
  private readonly now = signal(Date.now());

  readonly station = computed(() => {
    const s = this.session();
    return s ? s.stations.find((st) => st.key === s.currentStation) ?? null : null;
  });

  outcomeLabel(outcome: string | null): string {
    switch (outcome) {
      case 'LIVE_CONFIRMED': return 'Confirmed for this check';
      case 'RETRY_REQUIRED': return 'Try again';
      case 'INCONCLUSIVE': return 'Could not be confirmed';
      case 'SPOOF_SUSPECTED': return 'Needs review';
      default: return 'Not yet checked';
    }
  }

  readonly stepLabel = computed(() => {
    const st = this.station();
    return st ? `Station ${st.sequence} of ${this.session()!.stations.length}` : 'Identity verification';
  });

  readonly stateLabel = computed(() => {
    const s = this.ctrl.state();
    if (this.ctrl.uploading() && s.endsWith('PREVIEW')) return 'Uploading';
    return s.replace(/_/g, ' ').toLowerCase().replace(/^\w/, (c) => c.toUpperCase());
  });

  readonly retryInfo = computed(() => {
    const s = this.session();
    if (!s || s.isTerminal) return null;
    const verifying = s.stations.filter((st) => st.retriesUsed > 0 && (st.key === 'DOCUMENT_VERIFICATION' || st.key === 'BIOMETRIC_VERIFICATION'));
    return verifying.length
      ? verifying.map((st) => `${st.title}: retry ${st.retriesUsed} of ${st.maxRetries}${st.message ? `, ${st.message}` : ''}`).join(' · ')
      : null;
  });

  /** Countdown to the backend station deadline (corrected for client/server clock skew). */
  readonly remaining = computed(() => {
    const s = this.session();
    if (!s?.stationDeadline || s.isTerminal) return null;
    const skew = new Date(s.serverTime).getTime() - this.receivedAt(s.serverTime);
    const ms = new Date(s.stationDeadline).getTime() - (this.now() + skew);
    if (ms <= 0) return { text: '0:00', low: true };
    const sec = Math.ceil(ms / 1000);
    return { text: `${Math.floor(sec / 60)}:${String(sec % 60).padStart(2, '0')}`, low: sec <= 30 };
  });

  private readonly receivedTimes = new Map<string, number>();

  constructor() {
    const timer = setInterval(() => this.now.set(Date.now()), 1000);
    inject(DestroyRef).onDestroy(() => clearInterval(timer));
  }

  private receivedAt(serverTime: string): number {
    if (!this.receivedTimes.has(serverTime)) {
      this.receivedTimes.clear();
      this.receivedTimes.set(serverTime, Date.now());
    }
    return this.receivedTimes.get(serverTime)!;
  }
}
