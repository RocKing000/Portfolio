import { Injectable } from '@angular/core';

const STORAGE_KEY = 'ekyc.session';

export interface StoredSession {
  id: string;
  token: string;
}

/**
 * Holds the applicant session capability token. Persisted to sessionStorage so a page reload can
 * resume the same session; it never leaves this browser tab except as the request header.
 */
@Injectable({ providedIn: 'root' })
export class SessionTokenProvider {
  private current: StoredSession | null = this.restore();

  get stored(): StoredSession | null {
    return this.current;
  }

  set(id: string, token: string): void {
    this.current = { id, token };
    sessionStorage.setItem(STORAGE_KEY, JSON.stringify(this.current));
  }

  tokenFor(sessionId: string): string | null {
    return this.current && this.current.id.toLowerCase() === sessionId.toLowerCase() ? this.current.token : null;
  }

  clear(): void {
    this.current = null;
    sessionStorage.removeItem(STORAGE_KEY);
  }

  private restore(): StoredSession | null {
    try {
      const raw = sessionStorage.getItem(STORAGE_KEY);
      return raw ? (JSON.parse(raw) as StoredSession) : null;
    } catch {
      return null;
    }
  }
}
