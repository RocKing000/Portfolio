import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { CameraState } from '../../core/camera/camera-state-machine';
import { KycJourneyController } from '../../core/camera/kyc-journey.controller';
import { StationKey, StationStatus } from '../../core/models/api.models';
import { IconComponent } from '../../shared/components/icon.component';

type OpState = 'pending' | 'running' | 'done' | 'failed' | 'review' | 'skipped';

interface Operation {
  label: string;
  station: StationKey;
  runningIn: CameraState[];
  enabled: boolean;
  state: OpState;
  detail: string | null;
}

const fromStation = (status: StationStatus | undefined): OpState => {
  switch (status) {
    case 'COMPLETED': return 'done';
    case 'FAILED': return 'failed';
    case 'MANUAL_REVIEW': return 'review';
    case 'SKIPPED': return 'skipped';
    default: return 'pending';
  }
};

/** Server-side operations of the journey with their live state. */
@Component({
  selector: 'app-processing-panel',
  imports: [IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section class="card" aria-labelledby="ops-title">
      <div class="card-header">
        <h3 id="ops-title">Processing</h3>
        <span class="mock-tag" title="All processing in this build is performed by mock services">SIMULATED</span>
      </div>
      <ol class="ops">
        @for (op of operations(); track op.label) {
          <li [attr.data-state]="op.state">
            <span class="ico">
              @switch (op.state) {
                @case ('running') { <span class="spinner"></span> }
                @case ('done') { <app-icon name="check" [size]="14" [stroke]="3" /> }
                @case ('failed') { <app-icon name="x" [size]="14" [stroke]="3" /> }
                @case ('review') { <span class="bang">!</span> }
                @case ('skipped') { <app-icon name="skip" [size]="14" /> }
              }
            </span>
            <span class="label">{{ op.label }}</span>
            <span class="detail">{{ op.detail ?? stateText(op.state) }}</span>
          </li>
        }
      </ol>
      @if (canRetry()) {
        <div class="foot">
          <button type="button" class="btn btn-primary btn-sm" (click)="ctrl.retry()" [disabled]="ctrl.store.busy()">
            <app-icon name="refresh" [size]="16" /> Retry processing
          </button>
        </div>
      }
    </section>
  `,
  styles: `
    .mock-tag { font-size: 10px; font-weight: 800; letter-spacing: .08em; padding: 3px 7px; border-radius: 4px; background: var(--c-warning-50); color: var(--c-warning); border: 1px solid #fcd9a5; }
    .ops { list-style: none; margin: 0; padding: 8px 16px 12px; }
    li { display: grid; grid-template-columns: 24px 1fr auto; align-items: center; gap: 10px; padding: 8px 0; font-size: 13px; border-bottom: 1px dashed var(--c-border); }
    li:last-child { border-bottom: 0; }
    .ico { width: 22px; height: 22px; border-radius: 50%; display: grid; place-items: center; border: 2px solid var(--c-border-strong); color: var(--c-muted); }
    .label { font-weight: 600; color: var(--c-text-2); }
    .detail { font-size: 12px; color: var(--c-muted); }
    [data-state='running'] .ico { border-color: transparent; color: var(--c-primary); }
    [data-state='running'] .label { color: var(--c-primary); }
    [data-state='done'] .ico { background: var(--c-success); border-color: var(--c-success); color: #fff; }
    [data-state='failed'] .ico { background: var(--c-danger); border-color: var(--c-danger); color: #fff; }
    [data-state='review'] .ico { background: var(--c-warning); border-color: var(--c-warning); color: #fff; }
    [data-state='skipped'] { opacity: .55; }
    .bang { font-weight: 800; font-size: 12px; }
    .foot { padding: 0 16px 14px; }
  `,
})
export class ProcessingPanelComponent {
  readonly ctrl = inject(KycJourneyController);

  readonly operations = computed<Operation[]>(() => {
    const s = this.ctrl.store.session();
    const cam = this.ctrl.state();
    const st = (k: StationKey) => s?.stations.find((x) => x.key === k);
    const docV = st('DOCUMENT_VERIFICATION');
    const bio = st('BIOMETRIC_VERIFICATION');
    const result = st('VERIFICATION_RESULT');

    const ops: Operation[] = [
      { label: 'Document OCR', station: 'DOCUMENT_VERIFICATION', runningIn: ['DOCUMENT_CAPTURE_COMPLETED', 'OCR_PROCESSING'], enabled: (docV?.isEnabled ?? true) && (docV?.ocrEnabled ?? true), state: 'pending', detail: null },
      { label: 'Document validation', station: 'DOCUMENT_VERIFICATION', runningIn: ['DOCUMENT_VALIDATION'], enabled: docV?.isEnabled ?? true, state: 'pending', detail: null },
      { label: 'Face matching', station: 'BIOMETRIC_VERIFICATION', runningIn: ['FACE_MATCHING'], enabled: (bio?.isEnabled ?? true) && (!!s?.faceMatchActive || (bio?.faceMatchEnabled ?? true)), state: 'pending', detail: null },
      { label: 'Liveness check', station: 'BIOMETRIC_VERIFICATION', runningIn: ['LIVENESS_CHECK'], enabled: (bio?.isEnabled ?? true) && (bio?.livenessEnabled ?? true), state: 'pending', detail: null },
      { label: 'Final result', station: 'VERIFICATION_RESULT', runningIn: ['FINAL_PROCESSING'], enabled: true, state: 'pending', detail: null },
    ];

    for (const op of ops) {
      const station = op.station === 'DOCUMENT_VERIFICATION' ? docV : op.station === 'BIOMETRIC_VERIFICATION' ? bio : result;
      if (!op.enabled) op.state = 'skipped';
      else if (op.runningIn.includes(cam)) op.state = 'running';
      else op.state = fromStation(station?.status);
      if (op.state === 'pending' && station && station.retriesUsed > 0) op.detail = `Retry ${station.retriesUsed}/${station.maxRetries}`;
      if (op.state === 'review') op.detail = 'Manual review';
    }
    return ops;
  });

  readonly canRetry = computed(() => !!this.ctrl.store.session()?.processingPending && this.ctrl.state() === 'RETRY_REQUIRED');

  stateText(state: OpState): string {
    return { pending: 'Waiting', running: 'Running…', done: 'Done', failed: 'Failed', review: 'Review', skipped: 'Disabled' }[state];
  }
}
