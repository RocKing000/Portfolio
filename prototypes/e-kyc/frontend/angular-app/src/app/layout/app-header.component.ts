import { ChangeDetectionStrategy, Component, DestroyRef, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AuthStore } from '../core/auth/auth.store';
import { HealthStore, SettingsStore } from '../core/services/app-state.services';
import { KycSessionStore } from '../core/session/kyc-session.store';
import { IconComponent } from '../shared/components/icon.component';

@Component({
  selector: 'app-header',
  imports: [RouterLink, IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <header class="header">
      <a routerLink="/" class="brand" aria-label="E-KYC home">
        <span class="logo"><app-icon name="shield" [size]="18" /></span>
        <span class="word">E<span>-</span>KYC</span>
        <span class="tag">Identity Verification</span>
      </a>

      <span class="health" [attr.data-health]="health.status()" [title]="health.detail()">
        <span class="led"></span>{{ healthLabel() }}
      </span>

      <span class="spacer"></span>

      @if (session.reference(); as ref) {
        <span class="session" title="KYC session reference">
          <span class="k">Session</span><span class="mono">{{ ref }}</span>
        </span>
      }

      <a class="btn btn-ghost btn-sm" routerLink="/admin" data-testid="admin-link">
        <app-icon name="user" [size]="16" />
        {{ auth.user()?.displayName ?? 'Admin console' }}
      </a>
      <button type="button" class="btn btn-ghost btn-sm icon-only" (click)="settings.open.set(!settings.open())"
              aria-label="Settings" [attr.aria-expanded]="settings.open()">
        <app-icon name="settings" [size]="18" />
      </button>

      @if (settings.open()) {
        <div class="settings card" role="dialog" aria-label="Settings">
          <div class="card-header"><h3>Settings</h3>
            <button type="button" class="btn btn-ghost btn-sm" (click)="settings.open.set(false)" aria-label="Close"><app-icon name="x" [size]="16" /></button>
          </div>
          <div class="card-body stack">
            <label class="check"><input type="checkbox" [checked]="settings.settings().showEventLog"
              (change)="settings.update({ showEventLog: $any($event.target).checked })" /> Show workflow event log</label>
            <label class="check"><input type="checkbox" [checked]="settings.settings().mirrorSelfiePreview"
              (change)="settings.update({ mirrorSelfiePreview: $any($event.target).checked })" /> Mirror selfie preview</label>
            <div class="about">
              <div><span class="muted">Processing mode</span> <strong>MOCK (Phase 1)</strong></div>
              <div><span class="muted">API docs</span> <a href="/swagger" target="_blank" rel="noopener">Swagger UI</a></div>
              <div><span class="muted">Services</span> {{ health.detail() }}</div>
            </div>
          </div>
        </div>
      }
    </header>
  `,
  styles: `
    :host { display: block; position: sticky; top: 0; z-index: 20; }
    .header { position: relative; display: flex; align-items: center; gap: 14px; height: 56px; padding: 0 20px; background: #fff; border-bottom: 1px solid var(--c-border); }
    .brand { display: flex; align-items: center; gap: 10px; color: var(--c-text); text-decoration: none !important; }
    .logo { display: grid; place-items: center; width: 30px; height: 30px; border-radius: 8px; background: var(--c-ink); color: #fff; }
    .word { font-weight: 800; font-size: 17px; letter-spacing: .02em; }
    .word span { color: var(--c-primary); }
    .tag { font-size: 12px; color: var(--c-muted); padding-left: 10px; border-left: 1px solid var(--c-border); }
    .health { display: inline-flex; align-items: center; gap: 6px; font-size: 12px; font-weight: 600; color: var(--c-muted); padding: 3px 9px; border-radius: 999px; background: var(--c-surface-2); border: 1px solid var(--c-border); }
    .led { width: 7px; height: 7px; border-radius: 50%; background: var(--c-pending); }
    [data-health='healthy'] .led { background: #22c55e; }
    [data-health='degraded'] .led { background: #f59e0b; }
    [data-health='offline'] .led { background: #ef4444; }
    .spacer { flex: 1; }
    .session { display: inline-flex; align-items: center; gap: 8px; font-size: 12px; padding: 4px 10px; border-radius: 6px; background: var(--c-primary-50); color: var(--c-primary-600); }
    .session .k { font-weight: 700; text-transform: uppercase; font-size: 10px; letter-spacing: .06em; }
    .icon-only { width: 34px; padding: 0; }
    .settings { position: absolute; right: 16px; top: 60px; width: 320px; box-shadow: var(--shadow); }
    .stack { display: flex; flex-direction: column; gap: 12px; }
    .about { display: flex; flex-direction: column; gap: 6px; font-size: 12.5px; padding-top: 10px; border-top: 1px solid var(--c-border); }
    @media (max-width: 720px) { .tag, .health { display: none; } }
  `,
})
export class AppHeaderComponent {
  readonly health = inject(HealthStore);
  readonly settings = inject(SettingsStore);
  readonly session = inject(KycSessionStore);
  readonly auth = inject(AuthStore);

  constructor() {
    this.health.startPolling(inject(DestroyRef));
  }

  healthLabel(): string {
    return { checking: 'Checking…', healthy: 'Operational', degraded: 'Degraded', offline: 'Offline' }[this.health.status()];
  }
}
