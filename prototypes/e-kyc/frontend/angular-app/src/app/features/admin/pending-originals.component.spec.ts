import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthStore } from '../../core/auth/auth.store';
import { PendingOriginalsComponent } from './pending-originals.component';

describe('PendingOriginalsComponent', () => {
  const LIST = {
    retentionDays: 30, warningDays: 5, deletionActive: true,
    cases: [{ sessionId: 's1', reference: 'KYC-1', status: 'MANUAL_REVIEW', reviewStatus: 'PENDING', liveImages: 3,
      lastActivityAt: '2026-11-20T00:00:00Z', deleteAfter: '2026-12-20T00:00:00Z', extendedUntil: null, approachingExpiry: true, overdue: false }],
  };

  async function render(administrator: boolean) {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: AuthStore, useValue: { isAdministrator: signal(administrator) } }],
    });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(PendingOriginalsComponent);
    fixture.detectChanges();
    http.expectOne('/api/admin/retention/pending-originals').flush(LIST);
    await fixture.whenStable();
    fixture.detectChanges();
    const q = (id: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${id}"]`);
    return { http, fixture, q, cmp: fixture.componentInstance };
  }

  it('flags an approaching deletion and offers an extension to an administrator only', async () => {
    const operator = await render(false);
    expect(operator.q('pending-approaching')?.textContent).toContain('Within 5 days');
    expect(operator.q('pending-extend')).toBeNull();
    operator.http.verify();
  });

  it('sends the justification and days, then reloads', async () => {
    const t = await render(true);
    t.q('pending-extend')!.click();
    t.fixture.detectChanges();
    t.cmp.justification = 'Waiting for a second examiner to return';
    t.cmp.days = 7;
    const done = t.cmp.extend(LIST.cases[0]);
    const request = t.http.expectOne('/api/admin/sessions/s1/originals-extension');
    expect(request.request.body).toEqual({ justification: 'Waiting for a second examiner to return', days: 7 });
    request.flush({});
    await Promise.resolve();
    t.http.expectOne('/api/admin/retention/pending-originals').flush(LIST);
    await done;
    t.http.verify();
  });
});
