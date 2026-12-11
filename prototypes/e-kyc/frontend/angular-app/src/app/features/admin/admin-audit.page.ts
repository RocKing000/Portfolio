import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { ApiError, AuditLog, PagedResult } from '../../core/models/api.models';

@Component({
  selector: 'app-admin-audit-page',
  imports: [DatePipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <header class="page-head">
      <div><h1>Audit history</h1><p class="muted">Every administrative change with its previous and new value.</p></div>
      <button class="btn btn-sm" (click)="load(1)">Refresh</button>
    </header>
    @if (error()) { <div class="alert alert-danger">{{ error() }}</div> }
    <section class="card">
      <table class="table">
        <thead><tr><th>Timestamp</th><th>Administrator</th><th>Action</th><th>Entity</th><th>Previous value</th><th>New value</th></tr></thead>
        <tbody>
          @for (a of page()?.items ?? []; track a.id) {
            <tr>
              <td class="nowrap">{{ a.timestamp | date: 'medium' }}</td>
              <td><strong>{{ a.userName }}</strong>@if (a.ipAddress) { <div class="muted small">{{ a.ipAddress }}</div> }</td>
              <td><code>{{ a.action }}</code></td>
              <td class="small">{{ a.entityType }}<div class="muted mono">{{ a.entityId }}</div></td>
              <td><pre class="old">{{ pretty(a.previousValue) }}</pre></td>
              <td><pre class="new">{{ pretty(a.newValue) }}</pre></td>
            </tr>
          } @empty { <tr><td colspan="6" class="muted">No audit entries.</td></tr> }
        </tbody>
      </table>
      @if (page(); as p) {
        <div class="pager">
          <span class="muted">{{ p.total }} entries</span>
          <button class="btn btn-sm" [disabled]="p.page <= 1" (click)="load(p.page - 1)">Previous</button>
          <button class="btn btn-sm" [disabled]="p.page * p.pageSize >= p.total" (click)="load(p.page + 1)">Next</button>
        </div>
      }
    </section>
  `,
  styles: `
    .page-head { display: flex; justify-content: space-between; align-items: flex-end; margin-bottom: 18px; }
    h1 { font-size: 22px; } p { margin: 4px 0 0; }
    .small { font-size: 12px; } .nowrap { white-space: nowrap; }
    pre { margin: 0; font-size: 11.5px; white-space: pre-wrap; max-width: 320px; padding: 6px 8px; border-radius: 6px; }
    pre:empty { display: none; }
    .old { background: var(--c-danger-50); color: #7f1d1d; }
    .new { background: var(--c-success-50); color: #14532d; }
    code { font-size: 12px; }
    .pager { display: flex; gap: 10px; align-items: center; justify-content: flex-end; padding: 12px 16px; border-top: 1px solid var(--c-border); }
    .pager .muted { margin-right: auto; }
  `,
})
export class AdminAuditPage implements OnInit {
  private readonly api = inject(AdminApiService);
  readonly page = signal<PagedResult<AuditLog> | null>(null);
  readonly error = signal<string | null>(null);

  ngOnInit(): void {
    void this.load(1);
  }

  async load(page: number): Promise<void> {
    try {
      this.page.set(await firstValueFrom(this.api.auditLogs(page, 50)));
    } catch (e) {
      this.error.set((e as ApiError).message);
    }
  }

  pretty(json: string | null): string {
    if (!json) return '';
    try {
      const obj = JSON.parse(json) as Record<string, unknown>;
      return Object.entries(obj).map(([k, v]) => `${k}: ${typeof v === 'string' ? v : JSON.stringify(v)}`).join('\n');
    } catch {
      return json;
    }
  }
}
