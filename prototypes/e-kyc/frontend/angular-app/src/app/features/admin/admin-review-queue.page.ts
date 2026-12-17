import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { ReviewApiService } from '../../core/api/api.services';
import { AuthStore } from '../../core/auth/auth.store';
import { ApiError, PagedResult, ReviewAgeing, ReviewQueueItem, ReviewStatus } from '../../core/models/api.models';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';

const TABS: { status: ReviewStatus; label: string }[] = [
  { status: 'PENDING', label: 'Awaiting decision' },
  { status: 'INFO_REQUESTED', label: 'Waiting for applicant' },
  { status: 'APPROVED', label: 'Approved' },
  { status: 'REJECTED', label: 'Rejected' },
];

/** Work queue of sessions that need a human decision (oldest first). */
@Component({
  selector: 'app-admin-review-queue-page',
  imports: [RouterLink, DatePipe, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <header class="page-head">
      <div>
        <h1>Review queue</h1>
        <p class="muted">Sessions flagged by the (simulated) checks. Open a session to inspect evidence and extracted data, then decide.</p>
      </div>
    </header>

    <nav class="tabs" role="tablist">
      @for (t of tabs; track t.status) {
        <button type="button" role="tab" [attr.aria-selected]="status() === t.status" [class.on]="status() === t.status"
                (click)="select(t.status)" [attr.data-testid]="'tab-' + t.status">{{ t.label }}</button>
      }
    </nav>

    @if (error()) { <div class="alert alert-danger">{{ error() }}</div> }

    @if (status() === 'PENDING' && ageing(); as a) {
      <p class="ageing" data-testid="ageing">
        {{ a.waiting }} waiting.
        Age warning: @if (a.warningHours === null) { <strong>not set</strong> } @else { after {{ a.warningHours }} h ({{ a.warning }}) }.
        Escalation: @if (a.escalationHours === null) { <strong>not set</strong> } @else { after {{ a.escalationHours }} h ({{ a.escalated }}) }.
        <span class="muted">Age never decides or removes a case.</span>
      </p>
    }

    <section class="card">
      <table class="table">
        <thead><tr><th>Session</th><th>Flagged because</th><th>Round</th><th>Document</th><th>{{ status() === 'PENDING' || status() === 'INFO_REQUESTED' ? 'Waiting since' : 'Decided' }}</th><th></th></tr></thead>
        <tbody>
          @for (i of page()?.items ?? []; track i.sessionId) {
            <tr data-testid="review-row">
              <td><a class="mono" [routerLink]="['/admin/sessions', i.sessionId]">{{ i.reference }}</a>
                <div class="muted small">v{{ i.workflowVersion }} · created {{ i.createdAt | date: 'short' }}</div></td>
              <td class="reasons">@if (i.awaitingSecondApproval) { <div data-testid="awaiting-second"><strong>Awaiting second approval</strong></div> }@for (r of i.reasons; track $index) { <div>{{ r }}</div> } @empty { <span class="muted">Policy: review every session</span> }</td>
              <td>{{ i.round }}</td>
              <td>{{ i.documentType ?? '-' }}</td>
              <td data-testid="waiting">{{ i.waitingSince | date: 'short' }}
                @if (status() === 'PENDING' && i.waitingMinutes !== undefined) {
                  <div class="small" [attr.data-age]="i.ageState">{{ waited(i.waitingMinutes) }}
                    @if (i.ageState === 'ESCALATED') { <strong class="escalated">Escalated</strong> }
                    @else if (i.ageState === 'WARNING') { <strong class="warning">Age warning</strong> }
                  </div>
                }
              </td>
              <td><app-status-badge [status]="i.outcome" /></td>
            </tr>
          } @empty {
            <tr><td colspan="6" class="muted empty">{{ loading() ? 'Loading…' : 'Nothing here.' }}</td></tr>
          }
        </tbody>
      </table>
    </section>
  `,
  styles: `
    .page-head { margin-bottom: 12px; } h1 { font-size: 22px; } p { margin: 4px 0 0; }
    .tabs { display: flex; gap: 4px; margin-bottom: 12px; border-bottom: 1px solid var(--c-border); }
    .tabs button { border: 0; background: none; padding: 8px 12px; font: inherit; font-weight: 600; color: var(--c-muted); cursor: pointer; border-bottom: 2px solid transparent; }
    .tabs button.on { color: var(--c-primary); border-bottom-color: var(--c-primary); }
    .reasons { font-size: 12.5px; max-width: 420px; }
    .small { font-size: 11.5px; }
    .empty { text-align: center; padding: 24px; }
    .ageing { margin: 0 0 10px; font-size: 12.5px; }
    .escalated { color: var(--c-danger, #b42318); } .warning { color: var(--c-warning, #b54708); }
  `,
})
export class AdminReviewQueuePage implements OnInit {
  private readonly api = inject(ReviewApiService);
  readonly tabs = TABS;
  readonly status = signal<ReviewStatus>('PENDING');
  readonly page = signal<PagedResult<ReviewQueueItem> | null>(null);
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);
  readonly ageing = signal<ReviewAgeing | null>(null);
  private readonly auth = inject(AuthStore);

  ngOnInit(): Promise<void> {
    return this.load();
  }

  select(status: ReviewStatus): Promise<void> {
    this.status.set(status);
    return this.load();
  }

  waited(minutes: number): string {
    const hours = Math.floor(minutes / 60);
    return hours >= 24 ? `${Math.floor(hours / 24)} d ${hours % 24} h` : hours >= 1 ? `${hours} h ${minutes % 60} min` : `${minutes} min`;
  }

  async load(): Promise<void> {
    this.loading.set(true);
    this.error.set(null);
    try {
      this.page.set(await firstValueFrom(this.api.queue(this.status(), 1, 50)));
      // An approver-only account sees only the requests waiting for it, not the queue's ageing figures.
      if (!this.auth.isApproverOnly()) this.ageing.set(await firstValueFrom(this.api.ageing()));
    } catch (e) {
      this.error.set((e as ApiError).message);
    } finally {
      this.loading.set(false);
    }
  }
}
