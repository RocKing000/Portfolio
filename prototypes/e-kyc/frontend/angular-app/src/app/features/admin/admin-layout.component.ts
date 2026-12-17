import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthStore } from '../../core/auth/auth.store';
import { IconComponent } from '../../shared/components/icon.component';

@Component({
  selector: 'app-admin-layout',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="shell">
      <nav class="side" aria-label="Administration">
        <span class="eyebrow">Administration</span>
        @if (!auth.isApproverOnly()) {
          <a routerLink="/admin" [routerLinkActiveOptions]="{ exact: true }" routerLinkActive="on"><app-icon name="grid" />Dashboard</a>
          <a routerLink="/admin/sessions" routerLinkActive="on"><app-icon name="list" />Sessions</a>
        }
        <a routerLink="/admin/reviews" routerLinkActive="on" data-testid="nav-reviews"><app-icon name="inbox" />Review queue</a>
        @if (!auth.isApproverOnly()) {
          <a routerLink="/admin/workflows" routerLinkActive="on"><app-icon name="flow" />Workflow</a>
        }
        @if (auth.isAdministrator()) {
          <a routerLink="/admin/audit" routerLinkActive="on"><app-icon name="history" />Audit history</a>
        }
        <span class="grow"></span>
        <div class="me">
          <div><strong>{{ auth.user()?.displayName }}</strong><span class="muted">{{ auth.user()?.roles?.join(', ') }}</span></div>
          <button type="button" class="btn btn-ghost btn-sm" (click)="auth.logout()" aria-label="Sign out"><app-icon name="logout" [size]="16" /></button>
        </div>
        <a routerLink="/" class="back">← Back to KYC journey</a>
      </nav>
      <main class="content"><router-outlet /></main>
    </div>
  `,
  styles: `
    .shell { display: grid; grid-template-columns: 232px 1fr; min-height: calc(100vh - 56px); background: linear-gradient(to right, #fff 232px, transparent 232px); }
    .side { display: flex; flex-direction: column; gap: 4px; padding: 18px 12px; background: #fff; border-right: 1px solid var(--c-border); position: sticky; top: 56px; height: calc(100vh - 56px); }
    .side .eyebrow { padding: 0 10px 8px; }
    .side a { display: flex; gap: 10px; align-items: center; padding: 8px 10px; border-radius: 8px; color: var(--c-text-2); font-weight: 600; text-decoration: none; }
    .side a:hover { background: var(--c-surface-2); }
    .side a.on { background: var(--c-primary-50); color: var(--c-primary); }
    .grow { flex: 1; }
    .me { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 10px; border-top: 1px solid var(--c-border); font-size: 12.5px; }
    .me div { display: flex; flex-direction: column; }
    .back { font-size: 12.5px; font-weight: 500 !important; }
    .content { padding: 22px 26px 40px; min-width: 0; }
    @media (max-width: 860px) { .shell { grid-template-columns: 1fr; } .side { position: static; height: auto; flex-direction: row; flex-wrap: wrap; } .grow, .me .muted { display: none; } }
  `,
})
export class AdminLayoutComponent {
  readonly auth = inject(AuthStore);
}
