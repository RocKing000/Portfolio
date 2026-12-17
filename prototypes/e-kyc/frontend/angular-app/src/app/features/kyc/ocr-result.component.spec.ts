import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { OcrField, OcrResult } from '../../core/models/api.models';
import { OcrResultComponent } from './ocr-result.component';

const SESSION = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const RESULT = '9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d';
// Fictitious test identifier (format-valid, not a real PAN).
const FULL_PAN = 'ABCPD1234E';

function field(p: Partial<OcrField>): OcrField {
  return {
    name: 'name', label: 'Name', value: 'SAMPLE PERSON', maskedValue: null, isPrimaryIdentifier: false, sensitivity: 'PERSONAL',
    ocrConfidence: 0.97, extractionConfidence: 1, band: 'HIGH', validationStatus: 'VALID', validationCode: null, required: true, side: 'FRONT',
    ...p,
  };
}

function ocr(p: Partial<OcrResult> = {}): OcrResult {
  return {
    id: RESULT, attempt: 1, isCurrent: true, documentType: 'PAN', classificationConfidence: 0.95, recommendedAction: 'PROCEED',
    verificationLabel: 'OCR: text extracted, not verified', isMock: false, engine: 'rapidocr', engineVersion: '3.10.0',
    schemaVersion: 'ocr-result/1.0', catalogueVersion: 'IND-DOCS-2026.12-v1', maskingPolicyVersion: 'MASK-2026.12-v1',
    fields: [
      field({ name: 'panNumber', label: 'PAN', value: null, maskedValue: 'XXXXXX234E', isPrimaryIdentifier: true, sensitivity: 'PRIMARY_IDENTIFIER' }),
      field({}),
      field({ name: 'fatherName', label: "Father's name", value: null, band: 'LOW', validationStatus: 'MISSING', required: false, ocrConfidence: 0, extractionConfidence: 0 }),
      field({ name: 'dateOfBirth', label: 'Date of birth', value: '14/08/1990', band: 'MEDIUM', ocrConfidence: 0.7 }),
    ],
    warnings: [], reviewReasons: [], retryReasons: [], guidance: [], timings: {}, canUnmask: false, createdAt: '2026-12-05T10:00:00Z',
    rejectReasons: [], expiryStatus: null, expiryCode: null, expiryEvaluatedOn: null, expiryTimeZone: null,
    ...p,
  };
}

describe('OcrResultComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    vi.useRealTimers();
  });

  function render(result: OcrResult, allowUnmask = false) {
    const fixture = TestBed.createComponent(OcrResultComponent);
    fixture.componentRef.setInput('ocr', result);
    fixture.componentRef.setInput('sessionId', SESSION);
    fixture.componentRef.setInput('allowUnmask', allowUnmask);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const q = (id: string) => el.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
    return { fixture, el, q, cmp: fixture.componentInstance };
  }

  it('shows the masked identifier, the "not verified" label and the document type', () => {
    const { q, el } = render(ocr());
    expect(q('ocr-masked-id')?.textContent).toContain('XXXXXX234E');
    expect(q('ocr-label')?.textContent).toContain('text extracted, not verified');
    expect(q('ocr-doc-type')?.textContent).toContain('PAN card');
    expect(q('ocr-demo')).toBeNull(); // real engine: no demo chip
    expect(el.textContent).not.toContain(FULL_PAN);
  });

  it('shows a mock reading as simulated, never with its success recommendation', () => {
    const action = render(ocr({ isMock: true, recommendedAction: 'PROCEED' })).q('ocr-action')!;
    expect(action.textContent).toContain('Simulated, not verified');
    expect(action.getAttribute('data-tone')).toBe('warning');
  });

  it('labels mock OCR results as demo', () => {
    expect(render(ocr({ isMock: true })).q('ocr-demo')).not.toBeNull();
  });

  it('highlights missing and medium-confidence required fields', () => {
    const { el } = render(ocr());
    expect(el.querySelector('tr[data-field="fatherName"]')?.classList).toContain('attention');
    expect(el.querySelector('tr[data-field="fatherName"]')?.textContent).toContain('NOT READ');
    expect(el.querySelector('tr[data-field="dateOfBirth"]')?.classList).toContain('attention');
    expect(el.querySelector('tr[data-field="name"]')?.classList).not.toContain('attention');
    expect(el.querySelector('tr[data-field="name"] .chip')?.getAttribute('data-band')).toBe('HIGH');
  });

  it('shows guidance and the review state', () => {
    const { q } = render(ocr({ recommendedAction: 'MANUAL_REVIEW', guidance: ['Please use a masked Aadhaar.'] }));
    expect(q('ocr-action')?.getAttribute('data-tone')).toBe('warning');
    expect(q('ocr-guidance')?.textContent).toContain('masked Aadhaar');
  });

  it('never offers unmask to applicants, or when the server says it is not allowed', () => {
    expect(render(ocr({ canUnmask: true }), false).q('unmask-open')).toBeNull(); // applicant view
    expect(render(ocr({ canUnmask: false }), true).q('unmask-open')).toBeNull(); // operator, Aadhaar or purged
  });

  it('requires a reason, reveals the number in memory only and hides it after the expiry', async () => {
    vi.useFakeTimers();
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    const { q, cmp, fixture, el } = render(ocr({ canUnmask: true }), true);

    q('unmask-open')!.click();
    fixture.detectChanges();
    expect(q('unmask-dialog')).not.toBeNull();
    cmp.reason = 'short';
    fixture.detectChanges();
    expect((q('unmask-confirm') as HTMLButtonElement).disabled).toBe(true);
    await cmp.unmask(); // ignored below the minimum length
    http.expectNone(() => true);

    cmp.reason = '  Comparing with the document image  ';
    const done = cmp.unmask();
    const req = http.expectOne({ method: 'POST', url: `/api/admin/sessions/${SESSION}/ocr/${RESULT}/unmask` });
    expect(req.request.body).toEqual({ fieldName: 'panNumber', reason: 'Comparing with the document image' });
    req.flush({ fieldName: 'panNumber', value: FULL_PAN, expiresInSeconds: 3, notice: 'audited' });
    await done;
    fixture.detectChanges();
    expect(q('ocr-revealed')?.textContent).toContain(FULL_PAN);
    expect(q('unmask-dialog')).toBeNull();

    vi.advanceTimersByTime(3000);
    fixture.detectChanges();
    expect(q('ocr-revealed')).toBeNull();
    expect(q('ocr-masked-id')?.textContent).toContain('XXXXXX234E');
    expect(el.textContent).not.toContain(FULL_PAN);
    expect(setItem).not.toHaveBeenCalled();
    setItem.mockRestore();
  });

  it('shows a clear message when the server refuses', async () => {
    const { q, cmp, fixture } = render(ocr({ canUnmask: true }), true);
    cmp.openDialog();
    cmp.reason = 'Comparing with the document image';
    const done = cmp.unmask();
    http.expectOne(`/api/admin/sessions/${SESSION}/ocr/${RESULT}/unmask`)
      .flush({ code: 'FORBIDDEN', message: 'Forbidden' }, { status: 403, statusText: 'Forbidden' });
    await done;
    fixture.detectChanges();
    expect(q('unmask-error')?.textContent).toContain('Only Administrators');
    expect(q('ocr-revealed')).toBeNull();
  });

  it('forgets a revealed value when a different result is shown', async () => {
    const { q, cmp, fixture } = render(ocr({ canUnmask: true }), true);
    cmp.reason = 'Comparing with the document image';
    const done = cmp.unmask();
    http.expectOne(() => true).flush({ fieldName: 'panNumber', value: FULL_PAN, expiresInSeconds: 60, notice: '' });
    await done;
    fixture.componentRef.setInput('ocr', ocr({ id: 'another-result', canUnmask: true }));
    fixture.detectChanges();
    expect(q('ocr-revealed')).toBeNull();
    cmp.ngOnDestroy();
  });
  // rule R1: driving licence expiry
  const licence = (p: Partial<OcrResult>) => ocr({
    documentType: 'DRIVING_LICENSE', expiryEvaluatedOn: '2026-12-05', expiryTimeZone: 'Asia/Kolkata',
    fields: [field({ name: 'validTill', label: 'Valid till', value: '2026-12-04', sensitivity: 'DOCUMENT_META' })], ...p,
  });

  it('marks an expired licence as rejected and expired, distinct from a reading problem', () => {
    const { q } = render(licence({ recommendedAction: 'REJECT', rejectReasons: ['DOCUMENT_EXPIRED'], expiryStatus: 'EXPIRED', expiryCode: 'DOCUMENT_EXPIRED' }));
    expect(q('ocr-action')?.textContent).toContain('Rejected: document expired');
    expect(q('ocr-expiry')?.getAttribute('data-status')).toBe('EXPIRED');
    expect(q('ocr-expiry')?.textContent).toContain('cannot be approved');
    expect(q('ocr-expiry')?.textContent).toContain('2026-12-05 (Asia/Kolkata)');
  });

  it('shows an unresolved expiry as needing a reviewer, and a valid one as valid', () => {
    const un = render(licence({ recommendedAction: 'MANUAL_REVIEW', expiryStatus: 'UNRESOLVED', expiryCode: 'EXPIRY_DATE_AMBIGUOUS' }));
    expect(un.q('ocr-expiry')?.textContent).toContain('Expiry not established');
    expect(un.q('ocr-expiry')?.textContent).toContain('EXPIRY_DATE_AMBIGUOUS');
    un.fixture.componentRef.setInput('ocr', licence({ expiryStatus: 'VALID', expiryCode: 'EXPIRES_TODAY' }));
    un.fixture.detectChanges();
    expect(un.q('ocr-expiry')?.textContent).toContain('Licence valid');
    expect(un.q('ocr-expiry')?.textContent).toContain('expires today');
  });

  it('shows no expiry information for documents without an expiry rule', () => {
    const { q } = render(ocr());
    expect(q('ocr-expiry')).toBeNull();
  });

  it('flags only mandatory details the server did not accept, even when the reading itself looks fine', () => {
    const { el } = render(ocr({ fields: [
      field({ name: 'nationality', label: 'Nationality', mandatory: true, detailOutcome: 'UNCERTAIN', detailExplanation: 'No rule is configured.' }),
      field({ name: 'name', mandatory: true, detailOutcome: 'INVALID' }),
      field({ name: 'fatherName', required: false, mandatory: false, detailOutcome: 'UNCERTAIN' }),
      field({ name: 'dateOfBirth', mandatory: true, detailOutcome: 'VALID' }),
    ] }));
    const flag = (name: string) => el.querySelector(`[data-field="${name}"] [data-testid="ocr-flag"]`);
    expect(flag('nationality')?.textContent?.trim()).toBe('NEEDS CHECKING');
    expect(flag('nationality')?.getAttribute('title')).toBe('No rule is configured.');
    expect(flag('name')?.textContent?.trim()).toBe('NOT VALID');
    expect(flag('fatherName')).toBeNull();
    expect(flag('dateOfBirth')).toBeNull();
  });

  it('explains a check that did not pass, and says nothing about the ones that did', () => {
    const check = (rule: string, outcome: 'VALID' | 'UNCERTAIN', explanation: string) => ({ rule, fields: ['dateOfExpiry'], outcome, reason: 'R', explanation });
    const { q } = render(ocr({ detailChecks: [check('PASSPORT_NOT_EXPIRED', 'UNCERTAIN', 'The validity date has passed.'),
      check('PASSPORT_BIRTH_BEFORE_EXPIRY', 'VALID', 'In order.')] }));
    expect(q('ocr-open-checks')!.textContent).toContain('The validity date has passed.');
    expect(q('ocr-open-checks')!.textContent).not.toContain('In order.');
  });
});
