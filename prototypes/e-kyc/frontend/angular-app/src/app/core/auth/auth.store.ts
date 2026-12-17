import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AuthApiService } from '../api/api.services';
import { UserInfo } from '../models/api.models';

const STORAGE_KEY = 'ekyc.admin.auth';

interface StoredAuth {
  token: string;
  expiresAt: string;
  user: UserInfo;
}

export const ROLE_ADMINISTRATOR = 'Administrator';
/** Authority to answer another person's exception request. The server checks it again; the UI only narrows what it shows. */
export const ROLE_APPROVER = 'IndependentApprover';
export const ROLE_OPERATOR = 'KycOperator';

/**
 * Staff authentication state. The bearer token is kept in sessionStorage (cleared when the
 * browser tab closes) and revoked server-side on logout.
 */
@Injectable({ providedIn: 'root' })
export class AuthStore {
  private readonly api = inject(AuthApiService);
  private readonly router = inject(Router);
  private readonly state = signal<StoredAuth | null>(this.restore());

  readonly user = computed(() => this.state()?.user ?? null);
  readonly token = computed(() => this.state()?.token ?? null);
  readonly isAuthenticated = computed(() => this.state() !== null);
  readonly isAdministrator = computed(() => this.hasRole(ROLE_ADMINISTRATOR));
  /** A second approver with no other staff role: sees only the review queue and the cases in it. */
  readonly isApproverOnly = computed(
    () => this.hasRole(ROLE_APPROVER) && !this.hasRole(ROLE_ADMINISTRATOR) && !this.hasRole(ROLE_OPERATOR),
  );

  hasRole(role: string): boolean {
    return this.state()?.user.roles.includes(role) ?? false;
  }

  async login(userName: string, password: string): Promise<UserInfo> {
    const res = await firstValueFrom(this.api.login(userName, password));
    const stored: StoredAuth = { token: res.accessToken, expiresAt: res.expiresAt, user: res.user };
    sessionStorage.setItem(STORAGE_KEY, JSON.stringify(stored));
    this.state.set(stored);
    return res.user;
  }

  async logout(): Promise<void> {
    if (this.state()) {
      try {
        await firstValueFrom(this.api.logout());
      } catch {
        /* token may already be invalid */
      }
    }
    this.clear();
    await this.router.navigate(['/admin/login']);
  }

  /** Local sign-out (e.g. after a 401). */
  clear(): void {
    sessionStorage.removeItem(STORAGE_KEY);
    this.state.set(null);
  }

  private restore(): StoredAuth | null {
    try {
      const raw = sessionStorage.getItem(STORAGE_KEY);
      if (!raw) return null;
      const parsed = JSON.parse(raw) as StoredAuth;
      return new Date(parsed.expiresAt).getTime() > Date.now() ? parsed : null;
    } catch {
      return null;
    }
  }
}
