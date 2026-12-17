import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Evidence, OcrResult, ReviewContext, ReviewRecord } from '../../core/models/api.models';
import { ReviewPanelComponent } from './review-panel.component';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';

describe('ReviewPanelComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const BLOCKED: ReviewContext = {
    caseState: 'AWAITING_REVIEW', canDecide: true, exceptionRequired: true, pendingException: null, glossary: {},
    blockers: [{ code: 'SIMULATED_CHECK', outcome: 'SIMULATED', explanation: 'At least one check was SIMULATED.', id: 'SIMULATED_CHECK' }],
  };
  const CLEAR: ReviewContext = { ...BLOCKED, exceptionRequired: false, blockers: [] };
  const ELIGIBLE: ReviewContext = { ...BLOCKED, blockers: [
    { code: 'DETAILS_FIELD_UNCERTAIN', outcome: 'INCONCLUSIVE', explanation: 'A required detail.', id: 'f1', exceptionPermitted: true }] };
  const IMAGES = [
    { id: 'e1', evidenceType: 'DOCUMENT_FRONT', attempt: 1, isCurrent: true, deletedAt: null },
    { id: 'e0', evidenceType: 'SELFIE', attempt: 1, isCurrent: false, deletedAt: null },
  ] as Partial<Evidence>[];

  function render(reviewStatus = 'PENDING', sessionStatus = 'MANUAL_REVIEW', history: Partial<ReviewRecord>[] = [],
                  context: ReviewContext | null = CLEAR) {
    const fixture = TestBed.createComponent(ReviewPanelComponent);
    fixture.componentRef.setInput('sessionId', ID);
    fixture.componentRef.setInput('sessionStatus', sessionStatus);
    fixture.componentRef.setInput('reviewStatus', reviewStatus);
    fixture.componentRef.setInput('history', history);
    fixture.componentRef.setInput('context', context);
    fixture.componentRef.setInput('evidence', IMAGES);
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
    cmp.toggle('e1');

    const p = cmp.submit('APPROVE');
    const req = http.expectOne({ method: 'POST', url: `/api/reviews/${ID}/actions` });
    expect(req.request.body).toEqual({ action: 'APPROVE', comment: 'Document and selfie look consistent', evidenceRefs: ['e1'] });
    req.flush({ id: 'r1', action: 'APPROVE' });
    await p;

    expect(emitted.map((r) => r.id)).toEqual(['r1']);
    expect(cmp.comment).toBe('');
  });

  it('shows server conflicts (e.g. another reviewer decided first)', async () => {
    const { cmp } = render();
    cmp.comment = 'Looks fine';
    cmp.reasonCategory = 'DOCUMENT_MISMATCH';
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
    expect(el.querySelector('input:not([type="checkbox"])')).toBeNull(); // no manual entry of any value (checkboxes only cite images)
    expect((q('review-approve') as HTMLButtonElement).disabled).toBe(true);
    expect((q('review-reject') as HTMLButtonElement).disabled).toBe(false);
    cmp.comment = 'Validity date seen on the image';
    await cmp.submit('APPROVE');
    expect(cmp.error()).toContain('cannot be approved');
    http.expectNone(`/api/reviews/${ID}/actions`);

    cmp.reasonCategory = 'EXPIRED_DOCUMENT';
    const p = cmp.submit('REJECT');
    const req = http.expectOne(`/api/reviews/${ID}/actions`);
    expect(req.request.body).toEqual({ action: 'REJECT', comment: 'Validity date seen on the image', reasonCategory: 'EXPIRED_DOCUMENT' });
    req.flush({ id: 'r3', action: 'REJECT' });
    await p;
  });

  it('a valid licence or another document type approves without any entry', async () => {
    for (const [status, type] of [['VALID', 'DRIVING_LICENSE'], [null, 'PASSPORT']] as const) {
      const { cmp, q } = renderWithOcr(status, type);
      expect(q('review-expiry-unresolved')).toBeNull();
      expect((q('review-approve') as HTMLButtonElement).disabled).toBe(false);
      cmp.comment = 'All consistent';
      cmp.toggle('e1');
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

  it('offers no approval while a control that takes no exception has not passed', () => {
    const { q } = render('PENDING', 'MANUAL_REVIEW', [], { ...BLOCKED, blockers: [...ELIGIBLE.blockers, ...BLOCKED.blockers] });
    expect(q('review-no-exception')?.textContent).toContain('Takes no exception');
    expect((q('review-approve') as HTMLButtonElement).disabled).toBe(true);
    expect((q('review-reject') as HTMLButtonElement).disabled).toBe(false);
    expect(q('review-exception-barred')).not.toBeNull();
    expect(q('review-blockers')!.querySelector('input')).toBeNull(); // not even the eligible one can be ticked
  });

  it('asks for a second approver when checks did not pass, with a category, images and the blockers in words', async () => {
    const { cmp, q, el, fixture } = render('PENDING', 'MANUAL_REVIEW', [], ELIGIBLE);
    expect(q('review-blockers')?.textContent).toContain('A required detail.');
    expect(q('review-approve')?.textContent).toContain('Request exceptional approval');
    expect(el.querySelectorAll('[data-testid="review-evidence"] input').length).toBe(1); // replaced images cannot be cited

    cmp.comment = 'Both images were examined side by side';
    await cmp.submit('REQUEST_EXCEPTION');
    expect(cmp.error()).toContain('reason category');
    cmp.reasonCategory = 'POLICY_EXCEPTION';
    await cmp.submit('REQUEST_EXCEPTION');
    fixture.detectChanges();
    expect(cmp.error()).toContain('images');

    cmp.toggle('e1');
    await cmp.submit('REQUEST_EXCEPTION'); // nothing is excepted unless ticked
    expect(cmp.error()).toContain('Tick every check');
    (el.querySelector('[data-except="f1"]') as HTMLInputElement).click();
    const p = cmp.submit('REQUEST_EXCEPTION');
    const req = http.expectOne(`/api/reviews/${ID}/actions`);
    expect(req.request.body).toEqual({ action: 'REQUEST_EXCEPTION', comment: 'Both images were examined side by side',
      reasonCategory: 'POLICY_EXCEPTION', evidenceRefs: ['e1'], exceptedBlockers: ['f1'] });
    req.flush({ id: 'r', action: 'REQUEST_EXCEPTION' });
    await p;
  });

  it('keeps showing what an approved exception covered, apart from any check result', () => {
    const { q } = render('APPROVED', 'COMPLETED', [], { ...CLEAR, caseState: 'APPROVED', exception: { state: 'APPROVED', blockers: [
      { code: 'DETAILS_FIELD_UNCERTAIN', outcome: 'INCONCLUSIVE', explanation: 'A required detail. [passport / Address: NOT_EXTRACTED]', id: 'x1' }] } });
    const text = q('review-exception')!.textContent!;
    expect(text).toContain('Exception approved');
    expect(text).toContain('passport / Address');
    expect(text).toContain('does not pass a check');
    expect(q('review-blockers')).toBeNull();
  });

  const PENDING_REQUEST = { requestedBy: 'admin', reasonCategory: 'BIOMETRIC' as const, explanation: 'Compared by eye', evidenceRefs: ['e1'],
    requestedAt: '2026-12-13T10:00:00Z' };

  it('gives the requester no way to approve or refuse their own exception', () => {
    const { q } = render('PENDING', 'MANUAL_REVIEW', [], { ...BLOCKED, caseState: 'AWAITING_SECOND_APPROVAL',
      pendingException: { ...PENDING_REQUEST, requestedByYou: true } });
    expect(q('review-pending-exception')?.textContent).toContain('Awaiting second approval');
    expect(q('review-own-request')).not.toBeNull();
    for (const id of ['review-approve', 'review-approve-exception', 'review-refuse-exception']) expect(q(id)).toBeNull();
    expect(q('review-reject')).not.toBeNull();
    expect(q('review-cancel-exception')).not.toBeNull();
  });

  it('offers no approval to a reviewer without the authority, and says when nobody can give it', () => {
    const { q } = render('PENDING', 'MANUAL_REVIEW', [], { ...BLOCKED, caseState: 'AWAITING_SECOND_APPROVAL', canSecondApprove: false,
      secondApprovalBlockedReason: 'Only a person holding independent second-approval authority may approve.', eligibleApproverExists: false,
      pendingException: { ...PENDING_REQUEST, requestedByYou: false } });
    for (const id of ['review-approve-exception', 'review-refuse-exception', 'review-cancel-exception']) expect(q(id)).toBeNull();
    expect(q('review-not-eligible')?.textContent).toContain('authority');
    expect(q('review-no-approver')?.textContent).toContain('stays pending');
    expect(q('review-reject')).not.toBeNull();
  });

  it('lets an eligible independent approver approve or refuse the exception', async () => {
    const { cmp, q } = render('PENDING', 'MANUAL_REVIEW', [], { ...BLOCKED, canDecide: false, canSecondApprove: true,
      caseState: 'AWAITING_SECOND_APPROVAL', pendingException: { ...PENDING_REQUEST, requestedByYou: false } });
    expect(q('review-approve-exception')).not.toBeNull();
    expect(q('review-reject')).toBeNull();
    expect(q('review-approve')).toBeNull();
    cmp.comment = 'The explanation does not hold';
    const p = cmp.submit('REFUSE_EXCEPTION');
    const req = http.expectOne(`/api/reviews/${ID}/actions`);
    expect(req.request.body).toEqual({ action: 'REFUSE_EXCEPTION', comment: 'The explanation does not hold' });
    req.flush({ id: 'r', action: 'REFUSE_EXCEPTION' });
    await p;
  });

  it('gives an operator recommendations only', async () => {
    const { cmp, q } = render('PENDING', 'MANUAL_REVIEW', [], { ...BLOCKED, canDecide: false });
    expect(q('review-recommend-only')).not.toBeNull();
    for (const id of ['review-approve', 'review-reject', 'review-approve-exception']) expect(q(id)).toBeNull();
    cmp.comment = 'The images look consistent to me';
    const p = cmp.submit('RECOMMEND_APPROVAL');
    const req = http.expectOne(`/api/reviews/${ID}/actions`);
    expect(req.request.body).toEqual({ action: 'RECOMMEND_APPROVAL', comment: 'The images look consistent to me' });
    req.flush({ id: 'r', action: 'RECOMMEND_APPROVAL' });
    await p;
  });

  it('offers no decision while the approval checks are unknown', () => {
    const { q } = render('PENDING', 'MANUAL_REVIEW', [], null);
    expect(q('review-no-context')).not.toBeNull();
    for (const id of ['review-approve', 'review-reject', 'review-recommend-approval']) expect(q(id)).toBeNull();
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
