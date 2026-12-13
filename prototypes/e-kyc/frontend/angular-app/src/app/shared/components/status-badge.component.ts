import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

type Tone = 'pending' | 'active' | 'success' | 'warning' | 'danger' | 'neutral';

const TONES: Record<string, Tone> = {
  PENDING: 'pending',
  CREATED: 'pending',
  SKIPPED: 'neutral',
  ACTIVE: 'active',
  IN_PROGRESS: 'active',
  DRAFT: 'active',
  COMPLETED: 'success',
  PASSED: 'success',
  DEMO_PASSED: 'success',
  PUBLISHED: 'success',
  MANUAL_REVIEW: 'warning',
  WARNING: 'warning',
  SIMULATED: 'warning',
  INCONCLUSIVE: 'warning',
  FAILED: 'danger',
  DEMO_FAILED: 'danger',
  CANCELLED: 'neutral',
  RETIRED: 'neutral',
  EXPIRED: 'neutral',
  NOT_REQUIRED: 'neutral',
  INFO_REQUESTED: 'warning',
  APPROVED: 'success',
  REVIEW_APPROVED: 'success',
  REJECTED: 'danger',
  REVIEW_REJECTED: 'danger',
};

/** Coloured status pill used across the app (grey / blue / green / amber / red). */
@Component({
  selector: 'app-status-badge',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span class="badge" [attr.data-tone]="tone()"><span class="dot"></span>{{ label() }}</span>`,
  styles: `
    .badge {
      display: inline-flex; align-items: center; gap: 6px; height: 22px; padding: 0 8px;
      border-radius: 999px; font-size: 11px; font-weight: 700; letter-spacing: .04em; white-space: nowrap;
      background: var(--c-pending-50); color: var(--c-muted);
    }
    .dot { width: 6px; height: 6px; border-radius: 50%; background: currentColor; }
    [data-tone='active'] { background: var(--c-primary-50); color: var(--c-primary); }
    [data-tone='success'] { background: var(--c-success-50); color: var(--c-success); }
    [data-tone='warning'] { background: var(--c-warning-50); color: var(--c-warning); }
    [data-tone='danger'] { background: var(--c-danger-50); color: var(--c-danger); }
    [data-tone='neutral'] { background: #f1f5f9; color: #475569; }
  `,
})
export class StatusBadgeComponent {
  readonly status = input.required<string>();
  readonly text = input<string | null>(null);
  readonly tone = computed<Tone>(() => TONES[this.status()] ?? 'neutral');
  readonly label = computed(() => this.text() ?? this.status().replace(/_/g, ' '));
}
