import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { HealthApiService } from '../api/api.services';

export type ServiceHealth = 'checking' | 'healthy' | 'degraded' | 'offline';

/** Polls /health so the header can show whether the platform is operational. */
@Injectable({ providedIn: 'root' })
export class HealthStore {
  private readonly api = inject(HealthApiService);
  readonly status = signal<ServiceHealth>('checking');
  readonly detail = signal<string>('Checking services…');
  private timer: ReturnType<typeof setInterval> | null = null;

  startPolling(destroyRef: DestroyRef, intervalMs = 20_000): void {
    void this.check();
    this.timer ??= setInterval(() => void this.check(), intervalMs);
    destroyRef.onDestroy(() => {
      if (this.timer) clearInterval(this.timer);
      this.timer = null;
    });
  }

  async check(): Promise<void> {
    try {
      const report = await firstValueFrom(this.api.health());
      const processing = report.checks['processing-service'];
      const healthy = report.status === 'Healthy';
      this.status.set(healthy ? 'healthy' : 'degraded');
      this.detail.set(
        healthy
          ? 'All services operational (processing: mock)'
          : `Degraded: ${processing?.description ?? report.status}`,
      );
    } catch {
      this.status.set('offline');
      this.detail.set('API unreachable');
    }
  }
}

const SETTINGS_KEY = 'ekyc.settings';

export interface AppSettings {
  showEventLog: boolean;
  mirrorSelfiePreview: boolean;
}

/** Local UI preferences (persisted in localStorage; no personal data). */
@Injectable({ providedIn: 'root' })
export class SettingsStore {
  readonly settings = signal<AppSettings>(this.load());
  readonly open = signal(false);

  update(patch: Partial<AppSettings>): void {
    const next = { ...this.settings(), ...patch };
    this.settings.set(next);
    localStorage.setItem(SETTINGS_KEY, JSON.stringify(next));
  }

  private load(): AppSettings {
    const defaults: AppSettings = { showEventLog: false, mirrorSelfiePreview: true };
    try {
      return { ...defaults, ...(JSON.parse(localStorage.getItem(SETTINGS_KEY) ?? '{}') as Partial<AppSettings>) };
    } catch {
      return defaults;
    }
  }
}
