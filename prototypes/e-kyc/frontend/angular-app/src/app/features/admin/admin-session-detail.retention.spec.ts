import { NO_ERRORS_SCHEMA } from '@angular/core';
import { DatePipe, DecimalPipe, JsonPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { AdminApiService } from '../../core/api/api.services';
import { AuthStore } from '../../core/auth/auth.store';
import { AdminSessionDetail, CasePurge, RawImageState } from '../../core/models/api.models';
import { AdminSessionDetailPage } from './admin-session-detail.page';

/** What staff are told about raw images, per server verdict. Synthetic data only. */
describe('session detail: raw-image retention', () => {
  const purge = (status: CasePurge['status']): CasePurge => ({
    status, trigger: 'REVIEW_APPROVED', requiredAt: '2026-01-01T00:00:00Z', attempts: 2, lastAttemptAt: '2026-01-01T00:01:00Z',
    nextAttemptAt: '2026-01-01T00:02:00Z', lastFailure: status === 'INCOMPLETE' ? 'IMAGE_DELETE_FAILED' : null,
    completedAt: status === 'COMPLETED' ? '2026-01-01T00:03:00Z' : null, imagesDeleted: 0, valuesDeleted: 0,
  });

  async function render(state: RawImageState, warning: boolean, purgeRow: CasePurge | null = null): Promise<HTMLElement> {
    const detail = {
      state: { id: 'x', reference: 'KYC-TEST', stations: [], status: 'MANUAL_REVIEW', outcome: 'MANUAL_REVIEW', reviewStatus: 'NOT_REQUIRED', createdAt: '2026-01-01T00:00:00Z', workflowVersion: 1, statusMessage: null },
      result: { checks: [] }, events: [], evidence: [], allChecks: [], reviewHistory: [], evidenceAccessLog: [],
      retention: { onHold: !warning, holdReason: 'Awaiting manual review', purgeAfter: null, retentionDays: 30, canDelete: false },
      purge: purgeRow, rawImages: { state, warning, liveImages: 3 },
    } as unknown as AdminSessionDetail;
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: AdminApiService, useValue: { session: () => of(detail) } },
        { provide: AuthStore, useValue: { isAdministrator: () => false, isApproverOnly: () => false } },
      ],
    });
    // The page's real template; its child panels are left unrendered.
    TestBed.overrideComponent(AdminSessionDetailPage, { set: { imports: [DatePipe, DecimalPipe, JsonPipe, FormsModule], schemas: [NO_ERRORS_SCHEMA] } });
    const fixture = TestBed.createComponent(AdminSessionDetailPage);
    fixture.componentRef.setInput('id', 'x');
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  const warningOf = (el: HTMLElement) => el.querySelector('[data-testid="raw-image-warning"]');

  it.each<[RawImageState, string]>([
    ['IN_USE', 'while the case is being processed'],
    ['PURGE_PENDING', 'deletion is pending'],
    ['PURGED', 'were deleted'],
    ['NONE', 'No images retained'],
  ])('%s raises no warning', async (state, text) => {
    const el = await render(state, false);
    expect(warningOf(el)).toBeNull();
    expect(el.textContent).toContain(text);
  });

  it.each<[RawImageState, string]>([
    ['PURGE_FAILED', 'failed'],
    ['PURGE_OVERDUE', 'has not run'],
    ['RETENTION_OVERDUE', 'retention period ended'],
    ['RETENTION_UNRESOLVED', 'An administrator must decide'],
    ['INCONSISTENT', 'do not agree'],
  ])('%s is shown as a warning', async (state, text) => {
    expect(warningOf(await render(state, true))?.textContent).toContain(text);
  });

  it('distinguishes a pending deletion from a failed one, and never calls a contradicted record complete', async () => {
    const status = (el: HTMLElement) => el.querySelector('[data-testid="purge-status"]')!.textContent!;
    expect(status(await render('PURGE_PENDING', false, purge('PENDING')))).toContain('Deletion pending');
    expect(status(await render('PURGE_FAILED', true, purge('INCOMPLETE')))).toContain('IMAGE_DELETE_FAILED');
    expect(status(await render('INCONSISTENT', true, purge('COMPLETED')))).toContain('contradict');
  });
});
