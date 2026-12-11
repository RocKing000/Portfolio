import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { AdminSessionSummary, ApiError, PagedResult, SessionStatus } from '../../core/models/api.models';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';

@Component({
  selector: 'app-admin-sessions-page',
  imports: [RouterLink, DatePipe, FormsModule, StatusBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <header class="page-head">
      <div><h1>Session monitoring</h1><p class="muted">All KYC sessions, newest first.</p></div>
      <form class="filters" (ngSubmit)="load(1)">
        <input class="input" name="search" placeholder="Search reference…" [(ngModel)]="search" />
        <select class="input" name="status" [(ngModel)]="status" (ngModelChange)="load(1)">
          <option value="">All statuses</option>
          @for (s of statuses; track $index) { <option [value]="s">{{ s.replace('_', ' ') }}</option> }
        </select>
        <button class="btn" type="submit">Search</button>
      </form>
    </header>
    @if (error()) { <div class="alert alert-danger">{{ error() }}</div> }
    <section class="card">
      <table class="table">
        <thead><tr><th>Session</th><th>Created</th><th>Current station</th><th>Status</th><th>Completion</th><th>Outcome</th><th>Version</th></tr></thead>
        <tbody>
          @for (s of page()?.items ?? []; track s.id) {
            <tr class="clickable" [routerLink]="['/admin/sessions', s.id]" data-testid="session-row">
              <td><div class="mono">{{ s.reference }}</div><div class="muted id">{{ s.id }}</div></td>
              <td>{{ s.createdAt | date: 'medium' }}</td>
              <td>{{ label(s.currentStation) }}</td>
              <td><app-status-badge [status]="s.status" /></td>
              <td><div class="pbar"><span [style.width.%]="s.progressPercent"></span></div><span class="muted small">{{ s.progressPercent }}%</span></td>
              <td><app-status-badge [status]="s.outcome" />@if (s.reviewStatus === 'PENDING' || s.reviewStatus === 'INFO_REQUESTED') { <app-status-badge [status]="s.reviewStatus" [text]="s.reviewStatus === 'PENDING' ? 'TO REVIEW' : 'INFO REQUESTED'" /> }@if (s.purgeStatus === 'INCOMPLETE') { <app-status-badge status="FAILED" text="DELETION FAILED" /> }@if (s.purgeStatus === 'PENDING') { <app-status-badge status="PENDING" text="DELETION PENDING" /> }</td>
              <td>v{{ s.workflowVersion }}</td>
            </tr>
          } @empty { <tr><td colspan="7" class="muted">No sessions found.</td></tr> }
        </tbody>
      </table>
      @if (page(); as p) {
        <div class="pager">
          <span class="muted">{{ p.total }} session(s)</span>
          <button class="btn btn-sm" [disabled]="p.page <= 1" (click)="load(p.page - 1)">Previous</button>
          <span>Page {{ p.page }} of {{ pages(p) }}</span>
          <button class="btn btn-sm" [disabled]="p.page >= pages(p)" (click)="load(p.page + 1)">Next</button>
        </div>
      }
    </section>
  `,
  styles: `
    .page-head { display: flex; justify-content: space-between; align-items: flex-end; gap: 16px; margin-bottom: 18px; flex-wrap: wrap; }
    h1 { font-size: 22px; } p { margin: 4px 0 0; }
    .filters { display: flex; gap: 8px; } .filters .input { width: 200px; }
    .id { font-size: 11px; }
    .pbar { width: 90px; height: 6px; border-radius: 3px; background: var(--c-pending-50); overflow: hidden; display: inline-block; margin-right: 6px; vertical-align: middle; }
    .pbar span { display: block; height: 100%; background: var(--c-primary); }
    .small { font-size: 12px; }
    .pager { display: flex; gap: 12px; align-items: center; justify-content: flex-end; padding: 12px 16px; border-top: 1px solid var(--c-border); }
    .pager .muted { margin-right: auto; }
  `,
})
export class AdminSessionsPage implements OnInit {
  private readonly api = inject(AdminApiService);
  readonly page = signal<PagedResult<AdminSessionSummary> | null>(null);
  readonly error = signal<string | null>(null);
  readonly statuses: SessionStatus[] = ['CREATED', 'IN_PROGRESS', 'COMPLETED', 'MANUAL_REVIEW', 'FAILED', 'CANCELLED', 'EXPIRED'];
  search = '';
  status: SessionStatus | '' = '';

  ngOnInit(): void {
    void this.load(1);
  }

  async load(page: number): Promise<void> {
    try {
      this.page.set(await firstValueFrom(this.api.sessions({ page, pageSize: 20, status: this.status, search: this.search.trim() })));
      this.error.set(null);
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  pages(p: PagedResult<unknown>): number {
    return Math.max(1, Math.ceil(p.total / p.pageSize));
  }

  label(key: string): string {
    return key.replace(/_/g, ' ').toLowerCase().replace(/^\w/, (c) => c.toUpperCase());
  }
}
