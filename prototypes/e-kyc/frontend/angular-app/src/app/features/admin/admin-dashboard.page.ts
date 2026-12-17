import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { ApiError, Dashboard } from '../../core/models/api.models';
import { StatusBadgeComponent } from '../../shared/components/status-badge.component';
import { PendingOriginalsComponent } from './pending-originals.component';

@Component({
  selector: 'app-admin-dashboard-page',
  imports: [RouterLink, DatePipe, StatusBadgeComponent, PendingOriginalsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <header class="page-head">
      <div><h1>Dashboard</h1><p class="muted">KYC session activity across all workflow versions.</p></div>
      <button type="button" class="btn btn-sm" (click)="load()">Refresh</button>
    </header>
    @if (error()) { <div class="alert alert-danger">{{ error() }}</div> }
    @if (data(); as d) {
      <div class="kpis">
        <div class="card kpi"><span class="eyebrow">Total sessions</span><strong>{{ d.totalSessions }}</strong><span class="muted">{{ d.sessionsToday }} today</span></div>
        <div class="card kpi"><span class="eyebrow">In progress</span><strong class="blue">{{ d.inProgress }}</strong><span class="muted">created or active</span></div>
        <div class="card kpi"><span class="eyebrow">Completed</span><strong class="green">{{ d.completed }}</strong><span class="muted">{{ d.completionRate }}% of finished · demo / reviewed</span></div>
        <a class="card kpi link" routerLink="/admin/reviews" data-testid="kpi-review"><span class="eyebrow">Review queue</span><strong class="amber">{{ d.pendingReview }}</strong><span class="muted">awaiting decision · {{ d.infoRequested }} waiting for applicant</span></a>
        <div class="card kpi"><span class="eyebrow">Failed / cancelled</span><strong class="red">{{ d.failed }} / {{ d.cancelled }}</strong><span class="muted">demo outcomes</span></div>
        <div class="card kpi"><span class="eyebrow">Expired</span><strong>{{ d.expired }}</strong><span class="muted">idle &gt; {{ d.sessionIdleTimeoutMinutes }} min · images kept {{ d.evidenceRetentionDays }} days</span></div>
      </div>

      @if (d.purgeFailed) {
        <section class="card purge-alert" role="alert" data-testid="purge-failures">
          <strong>{{ d.purgeFailed }} case(s): raw-image deletion failed or overdue.</strong>
          <span>@for (s of d.purgeFailures ?? []; track s.id) { <a class="mono" [routerLink]="['/admin/sessions', s.id]">{{ s.reference }}</a> }</span>
        </section>
      }
      @if (d.purgePending) { <p class="muted" data-testid="purge-pending">{{ d.purgePending }} case(s) waiting for deletion after a final decision.</p> }

      <app-pending-originals />

      <div class="cols">
        <section class="card">
          <div class="card-header"><h2>Recent sessions</h2><a routerLink="/admin/sessions">View all</a></div>
          <table class="table">
            <thead><tr><th>Reference</th><th>Created</th><th>Station</th><th>Status</th><th>Progress</th></tr></thead>
            <tbody>
              @for (s of d.recentSessions; track s.id) {
                <tr class="clickable" [routerLink]="['/admin/sessions', s.id]">
                  <td class="mono">{{ s.reference }}</td>
                  <td>{{ s.createdAt | date: 'short' }}</td>
                  <td>{{ label(s.currentStation) }}</td>
                  <td><app-status-badge [status]="s.status" /></td>
                  <td>{{ s.progressPercent }}%</td>
                </tr>
              } @empty { <tr><td colspan="5" class="muted">No sessions yet.</td></tr> }
            </tbody>
          </table>
        </section>

        <div class="stack">
          <section class="card">
            <div class="card-header"><h2>Platform</h2></div>
            <dl class="card-body facts">
              <dt>Active workflow</dt><dd>v{{ d.activeWorkflowVersion }} @if (d.hasDraft) { <app-status-badge status="DRAFT" text="DRAFT PENDING" /> }</dd>
              <dt>Processing service</dt><dd>{{ d.processingServiceStatus }}</dd>
            </dl>
          </section>
          <section class="card">
            <div class="card-header"><h2>Active sessions by station</h2></div>
            <div class="card-body bars">
              @for (b of d.byCurrentStation; track b.key) {
                <div class="bar"><span>{{ label(b.key) }}</span><span class="track"><span [style.width.%]="pct(b.count, d.inProgress)"></span></span><strong>{{ b.count }}</strong></div>
              } @empty { <span class="muted">No active sessions.</span> }
            </div>
          </section>
          <section class="card">
            <div class="card-header"><h2>Sessions by workflow version</h2></div>
            <div class="card-body bars">
              @for (b of d.byWorkflowVersion; track b.key) {
                <div class="bar"><span>{{ b.key }}</span><span class="track"><span [style.width.%]="pct(b.count, d.totalSessions)"></span></span><strong>{{ b.count }}</strong></div>
              }
            </div>
          </section>
        </div>
      </div>
    } @else if (!error()) { <p class="muted">Loading…</p> }
  `,
  styles: `
    .page-head { display: flex; justify-content: space-between; align-items: flex-end; margin-bottom: 18px; }
    h1 { font-size: 22px; } p { margin: 4px 0 0; }
    .purge-alert { padding: 12px 16px; margin-bottom: 16px; border-color: var(--c-danger); display: flex; gap: 12px; flex-wrap: wrap; }
    .purge-alert a { margin-right: 10px; }
    .kpis { display: grid; grid-template-columns: repeat(6, minmax(0, 1fr)); gap: 12px; margin-bottom: 16px; }
    .kpi.link { color: inherit; text-decoration: none; } .kpi.link:hover { border-color: var(--c-warning); }
    .kpi { padding: 14px 16px; display: flex; flex-direction: column; gap: 2px; }
    .kpi strong { font-size: 26px; }
    .kpi .muted { font-size: 12px; }
    .blue { color: var(--c-primary); } .green { color: var(--c-success); } .amber { color: var(--c-warning); } .red { color: var(--c-danger); }
    .cols { display: grid; grid-template-columns: minmax(0, 1.6fr) minmax(0, 1fr); gap: 16px; align-items: start; }
    .stack { display: flex; flex-direction: column; gap: 16px; }
    .facts { display: grid; grid-template-columns: auto 1fr; gap: 8px 14px; margin: 0; }
    .facts dt { color: var(--c-muted); } .facts dd { margin: 0; font-weight: 600; display: flex; gap: 8px; align-items: center; }
    .bars { display: flex; flex-direction: column; gap: 8px; }
    .bar { display: grid; grid-template-columns: 150px 1fr 30px; gap: 10px; align-items: center; font-size: 12.5px; }
    .track { height: 8px; border-radius: 4px; background: var(--c-pending-50); overflow: hidden; }
    .track span { display: block; height: 100%; background: var(--c-primary); border-radius: 4px; }
    @media (max-width: 1200px) { .kpis { grid-template-columns: repeat(3, 1fr); } .cols { grid-template-columns: 1fr; } }
  `,
})
export class AdminDashboardPage implements OnInit {
  private readonly api = inject(AdminApiService);
  readonly data = signal<Dashboard | null>(null);
  readonly error = signal<string | null>(null);

  ngOnInit(): void {
    void this.load();
  }

  async load(): Promise<void> {
    try {
      this.data.set(await firstValueFrom(this.api.dashboard()));
      this.error.set(null);
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  label(key: string): string {
    return key.replace(/_/g, ' ').toLowerCase().replace(/^\w/, (c) => c.toUpperCase());
  }

  pct(n: number, total: number): number {
    return total ? Math.round((n * 100) / total) : 0;
  }
}
