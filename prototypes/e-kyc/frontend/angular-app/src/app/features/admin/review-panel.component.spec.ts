import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { OcrResult, ReviewRecord } from '../../core/models/api.models';
import { ReviewPanelComponent } from './review-panel.component';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';

describe('ReviewPanelComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function render(reviewStatus = 'PENDING', sessionStatus = 'MANUAL_REVIEW', history: Partial<ReviewRecord>[] = []) {
    const fixture = TestBed.createComponent(ReviewPanelComponent);
    fixture.componentRef.setInput('sessionId', ID);
    fixture.componentRef.setInput('sessionStatus', sessionStatus);
    fixture.componentRef.setInput('reviewStatus', reviewStatus);
    fixture.componentRef.setInput('history', history);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const q = (id: string) => el.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
    return { fixture, el, q, cmp: fixture.componentInstance };
  }

  it('offers approve and reject only, while a decision is pending', () => {
    const pending = render();
    expect(pending.q('review-approve')).not.toBeNull();
    expect(pending.q('review-reject')).not.toBeNull();
    expect(pending.q('review-request-info')).toBeNull(); // no other decision exists

    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    const decided = render('APPROVED', 'COMPLETED');
    expect(decided.q('review-approve')).toBeNull();
    expect(decided.q('review-add-comment')).not.toBeNull(); // comments stay possible
  });

  it('requires a reviewer comment before sending anything', async () => {
    const { cmp, fixture, el } = render();
    await cmp.submit('APPROVE');
    fixture.detectChanges();
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('reviewer comment');
    http.expectNone(`/api/reviews/${ID}/actions`);
  });

  it('posts the decision with the comment and emits the new record', async () => {
    const { cmp } = render();
    const emitted: ReviewRecord[] = [];
    cmp.changed.subscribe((r) => emitted.push(r));
    cmp.comment = '  Document and selfie look consistent  ';

    const p = cmp.submit('APPROVE');
    const req = http.expectOne({ method: 'POST', url: `/api/reviews/${ID}/actions` });
    expect(req.request.body).toEqual({ action: 'APPROVE', comment: 'Document and selfie look consistent' });
    req.flush({ id: 'r1', action: 'APPROVE' });
    await p;

    expect(emitted.map((r) => r.id)).toEqual(['r1']);
    expect(cmp.comment).toBe('');
  });

  it('shows server conflicts (e.g. another reviewer decided first)', async () => {
    const { cmp } = render();
    cmp.comment = 'Looks fine';
    const p = cmp.submit('REJECT');
    http.expectOne(`/api/reviews/${ID}/actions`).flush(
      { title: 'The session is not awaiting a review decision.', code: 'NOT_AWAITING_REVIEW' },
      { status: 409, statusText: 'Conflict' },
    );
    await p;
    expect(cmp.error()).toBeTruthy();
    expect(cmp.busy()).toBe(false);
  });

  // rule R1: driving licence expiry
  function renderWithOcr(expiryStatus: string | null, documentType = 'DRIVING_LICENSE') {
    const r = render();
    r.fixture.componentRef.setInput('ocr', { documentType, expiryStatus, expiryCode: null } as Partial<OcrResult>);
    r.fixture.detectChanges();
    return r;
  }

  it('an expired licence cannot be approved: the button is disabled and nothing is sent', async () => {
    const { cmp, q } = renderWithOcr('EXPIRED');
    expect(q('review-expired')?.textContent).toContain('cannot be approved');
    expect((q('review-approve') as HTMLButtonElement).disabled).toBe(true);
    expect((q('review-reject') as HTMLButtonElement).disabled).toBe(false);
    expect(q('review-expired')?.querySelector('input')).toBeNull(); // nothing to override EXPIRED with
    cmp.comment = 'Looks fine to me';
    await cmp.submit('APPROVE');
    expect(cmp.error()).toContain('expired');
    http.expectNone(`/api/reviews/${ID}/actions`);
  });

  it('an unresolved expiry cannot be approved and offers no field to type a date into', async () => {
    const { cmp, q, el } = renderWithOcr('UNRESOLVED');
    expect(q('review-expiry-unresolved')?.textContent).toContain('cannot be approved');
    expect(el.querySelector('input')).toBeNull(); // no manual entry of any value
    expect((q('review-approve') as HTMLButtonElement).disabled).toBe(true);
    expect((q('review-reject') as HTMLButtonElement).disabled).toBe(false);
    cmp.comment = 'Validity date seen on the image';
    await cmp.submit('APPROVE');
    expect(cmp.error()).toContain('cannot be approved');
    http.expectNone(`/api/reviews/${ID}/actions`);

    const p = cmp.submit('REJECT');
    const req = http.expectOne(`/api/reviews/${ID}/actions`);
    expect(req.request.body).toEqual({ action: 'REJECT', comment: 'Validity date seen on the image' });
    req.flush({ id: 'r3', action: 'REJECT' });
    await p;
  });

  it('a valid licence or another document type approves without any entry', async () => {
    for (const [status, type] of [['VALID', 'DRIVING_LICENSE'], [null, 'PASSPORT']] as const) {
      const { cmp, q } = renderWithOcr(status, type);
      expect(q('review-expiry-unresolved')).toBeNull();
      expect((q('review-approve') as HTMLButtonElement).disabled).toBe(false);
      cmp.comment = 'All consistent';
      const p = cmp.submit('APPROVE');
      const req = http.expectOne(`/api/reviews/${ID}/actions`);
      expect(req.request.body.documentExpiryDate).toBeUndefined();
      req.flush({ id: 'x', action: 'APPROVE' });
      await p;
      TestBed.resetTestingModule();
      TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
      http = TestBed.inject(HttpTestingController);
    }
  });

  it('renders the append-only review history', () => {
    const { el } = render('APPROVED', 'COMPLETED', [
      { id: 'a', action: 'REQUEST_INFO', round: 1, reviewerName: 'operator', comment: 'Selfie dark', applicantMessage: 'Retake selfie',
        recaptureTarget: 'SELFIE', createdAt: '2026-12-05T10:00:00Z', statusBefore: 'MANUAL_REVIEW', statusAfter: 'IN_PROGRESS', outcomeAfter: 'PENDING' },
      { id: 'b', action: 'APPROVE', round: 2, reviewerName: 'admin', comment: 'OK now', applicantMessage: null, recaptureTarget: null,
        createdAt: '2026-12-05T11:00:00Z', statusBefore: 'MANUAL_REVIEW', statusAfter: 'COMPLETED', outcomeAfter: 'REVIEW_APPROVED' },
    ] as Partial<ReviewRecord>[]);
    const items = [...el.querySelectorAll('[data-testid="review-history"] li')];
    expect(items.map((i) => i.getAttribute('data-action'))).toEqual(['REQUEST_INFO', 'APPROVE']);
    expect(items[0].textContent).toContain('Retake selfie');
  });
});
