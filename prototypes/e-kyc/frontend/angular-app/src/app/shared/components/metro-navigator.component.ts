import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StationKey, StationStatus } from '../../core/models/api.models';
import { IconComponent } from './icon.component';

export interface MetroStation {
  key: StationKey;
  sequence: number;
  title: string;
  status: StationStatus;
  isEnabled: boolean;
  message?: string | null;
}

export type SegmentState = 'done' | 'arriving' | 'review' | 'failed' | 'idle';

const PASSED: ReadonlySet<StationStatus> = new Set(['COMPLETED', 'SKIPPED', 'MANUAL_REVIEW']);

const STATUS_LABEL: Record<StationStatus, string> = {
  PENDING: 'Pending',
  ACTIVE: 'In progress',
  COMPLETED: 'Completed',
  FAILED: 'Failed',
  MANUAL_REVIEW: 'Manual review',
  SKIPPED: 'Skipped',
};

/** State of the track segment between station i and i+1. */
export function segmentState(stations: readonly MetroStation[], i: number): SegmentState {
  const from = stations[i];
  const next = stations[i + 1];
  if (!from || !next || !PASSED.has(from.status)) return 'idle';
  switch (next.status) {
    case 'ACTIVE':
      return 'arriving';
    case 'FAILED':
      return 'failed';
    case 'MANUAL_REVIEW':
      return 'review';
    case 'COMPLETED':
    case 'SKIPPED':
      return 'done';
    default:
      return 'idle';
  }
}

/**
 * Metro-style journey navigator: the KYC journey drawn as a railway line with six stations.
 * Purely presentational; statuses come from the backend session state.
 */
@Component({
  selector: 'app-metro-navigator',
  imports: [IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <nav class="metro" [class.compact]="compact()" [attr.aria-label]="ariaLabel()">
      @if (lineLabel()) {
        <div class="line-badge" aria-hidden="true">
          <span class="line-dot"></span>{{ lineLabel() }}
        </div>
      }
      <div class="scroller">
        <ol class="track">
          @for (st of stations(); track st.key; let i = $index, last = $last, first = $first) {
            <li
              class="station"
              [attr.data-status]="st.status"
              [class.terminus]="first || last"
              [class.selected]="selectable() && selectedKey() === st.key"
              [attr.aria-current]="st.status === 'ACTIVE' ? 'step' : null"
              [attr.data-testid]="'station-' + st.key"
            >
              @if (!last) {
                <span class="segment" [attr.data-segment]="segments()[i]" aria-hidden="true"></span>
              }
              <button
                type="button"
                class="node"
                [disabled]="!selectable()"
                (click)="stationSelected.emit(st.key)"
                [attr.aria-label]="st.sequence + '. ' + st.title + ': ' + statusLabel(st.status)"
              >
                <span class="ring">
                  @switch (st.status) {
                    @case ('COMPLETED') { <app-icon name="check" [size]="20" [stroke]="3" /> }
                    @case ('FAILED') { <app-icon name="x" [size]="18" [stroke]="3" /> }
                    @case ('MANUAL_REVIEW') { <span class="glyph">!</span> }
                    @default { <span class="num">{{ st.sequence }}</span> }
                  }
                </span>
              </button>
              <div class="label">
                <span class="name">{{ st.title }}</span>
                <span class="state">{{ statusLabel(st.status) }}</span>
              </div>
            </li>
          }
        </ol>
      </div>
    </nav>
  `,
  styleUrl: './metro-navigator.component.scss',
})
export class MetroNavigatorComponent {
  readonly stations = input.required<MetroStation[]>();
  readonly lineLabel = input<string | null>(null);
  readonly compact = input(false);
  readonly selectable = input(false);
  readonly selectedKey = input<StationKey | null>(null);
  readonly ariaLabel = input('KYC journey progress');
  readonly stationSelected = output<StationKey>();

  readonly segments = computed(() => this.stations().map((_, i) => segmentState(this.stations(), i)));

  statusLabel(status: StationStatus): string {
    return STATUS_LABEL[status];
  }
}
