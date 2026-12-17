import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { CheckResult, KycResult } from '../../core/models/api.models';
import { ResultPanelComponent } from './result-panel.component';

function fm(patch: Partial<CheckResult> = {}): CheckResult {
  return {
    checkType: 'FACE_MATCH', station: 'BIOMETRIC_VERIFICATION', status: 'WARNING', score: null, threshold: null,
    summary: 'Your face could not be compared with your document photos automatically. A reviewer will look at this session.',
    isMock: false, attempt: 1, createdAt: '2026-12-06T10:00:00Z', outcomeCode: 'INCONCLUSIVE', reasonCodes: ['MODEL_UNAVAILABLE'],
    contractVersion: 'face-match-outcome/2.0', ...patch,
  };
}

function liveness(patch: Partial<CheckResult> = {}): CheckResult {
  return {
    checkType: 'LIVENESS', station: 'BIOMETRIC_VERIFICATION', status: 'WARNING', score: null, threshold: null,
    summary: 'INCONCLUSIVE: PAD_UNAVAILABLE. Identity was not matched.', isMock: false, attempt: 1, createdAt: '2026-12-06T10:00:00Z', ...patch,
  };
}

function result(faceMatch: CheckResult | null, live: CheckResult | null): KycResult {
  return {
    sessionId: 's', reference: 'KYC-1', status: 'MANUAL_REVIEW', outcome: 'MANUAL_REVIEW', isDemo: true, allResultsSimulated: false,
    disclaimer: 'demo', workflowVersion: 1, documentType: 'PASSPORT', extractedFields: [], faceMatch, liveness: live, checks: [], warnings: [],
    manualReviewRequired: true, completedAt: null, reviewStatus: 'PENDING', ocr: null,
  } as unknown as KycResult;
}

function render(r: KycResult): HTMLElement {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const f = TestBed.createComponent(ResultPanelComponent);
  f.componentRef.setInput('result', r);
  f.detectChanges();
  return f.nativeElement as HTMLElement;
}

describe('ResultPanel: Phase 4 face match', () => {
  it('shows the outcome headline and no percentage when the model is unavailable', () => {
    const el = render(result(fm(), null));
    expect(el.querySelector('[data-testid="face-match-headline"]')?.textContent).toContain('Unable to compare automatically');
    const bio = el.querySelector('.bio')!.textContent!;
    expect(bio).not.toMatch(/\d+(\.\d+)?\s*%/);
    expect(bio.toLowerCase()).not.toContain('threshold');
  });

  it('sends a missing portrait to a reviewer without asking the applicant to recapture', () => {
    const el = render(result(fm({ outcomeCode: 'PORTRAIT_NOT_FOUND', reasonCodes: ['PORTRAIT_NOT_FOUND'] }), null));
    expect(el.querySelector('[data-testid="face-match-headline"]')?.textContent).toContain('Manual review required');
    expect(el.querySelector('[data-testid="face-match-detail"]')?.textContent).toContain('not a rejection');
  });

  it('shows liveness and face matching as two separate results', () => {
    const el = render(result(fm(), liveness()));
    const metrics = Array.from(el.querySelectorAll('.bio .metric'));
    expect(metrics.length).toBe(2);
    expect(metrics[0].textContent).toContain('Face match');
    expect(metrics[1].textContent).toContain('Liveness');
    expect(metrics[0].textContent).not.toContain('PAD_UNAVAILABLE');
    expect(el.querySelector('[data-testid="liveness-summary"]')?.textContent).toContain('PAD_UNAVAILABLE');
  });

  it('a confirmed-looking liveness never changes the face-match text', () => {
    const live = liveness({ status: 'PASSED', summary: 'LIVE_CONFIRMED: PAD_BONA_FIDE. Identity was not matched.' });
    const el = render(result(fm(), live));
    expect(el.querySelector('[data-testid="face-match-headline"]')?.textContent).toContain('Unable to compare automatically');
  });

  it('keeps the legacy simulated display for rows without a Phase 4 outcome', () => {
    const legacy = fm({ outcomeCode: null, reasonCodes: null, score: 0.93, threshold: 0.8, isMock: true, status: 'PASSED', summary: 'Similarity 0.930' });
    const el = render(result(legacy, null));
    expect(el.querySelector('[data-testid="face-match-headline"]')).toBeNull();
    expect(el.querySelector('.bio')!.textContent).toContain('93');
  });

  it('shows a simulated check as simulated even if it arrives marked as passed', () => {
    const legacy = fm({ outcomeCode: null, reasonCodes: null, score: 0.93, threshold: 0.8, isMock: true, status: 'PASSED', summary: 'Similarity 0.930' });
    const metric = render(result(legacy, null)).querySelector('.bio .metric')!;
    expect(metric.getAttribute('data-status')).toBe('SIMULATED');
    expect(metric.textContent).toContain('SIMULATED');
    expect(metric.textContent).not.toContain('PASSED');
  });

  it('says not performed when no face-match check exists', () => {
    const el = render(result(null, null));
    expect(el.querySelector('.bio')!.textContent).toContain('not performed');
  });
});

describe('ResultPanel: approval by exception', () => {
  it('says so, and only then', () => {
    const approved = { ...result(null, null), reviewStatus: 'APPROVED', approvedByException: true } as KycResult;
    expect(render(approved).querySelector('[data-testid="approved-by-exception"]')?.textContent).toContain('verifies nothing');
    TestBed.resetTestingModule();
    expect(render({ ...approved, approvedByException: false }).querySelector('[data-testid="approved-by-exception"]')).toBeNull();
  });
});
