import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { OCR_DOCUMENTS } from '../../core/models/ocr-registry';
import { OcrDocumentsComponent } from './ocr-documents.component';

const ID = '3f2b8a1e-0c4d-4e5f-9a6b-7c8d9e0f1a2b';
const LIST = `/api/admin/sessions/${ID}/ocr`;
const TEXT = `${LIST}/r1/text`;

const field = (over: object) => ({
  name: 'passportNumber', label: 'Passport number', value: null, maskedValue: 'XXXX6543', isPrimaryIdentifier: true,
  required: true, side: 'FRONT', status: 'USABLE', source: 'VIZ_AND_MRZ', reconciliation: 'AGREEMENT', candidates: [], notes: [],
  validationStatus: 'VALID', ...over,
});

const result = (over: object = {}) => ({
  id: 'r1', isCurrent: true, documentType: 'PASSPORT', reviewReasons: ['DATEOFBIRTH_VIZ_MRZ_CONFLICT'], fieldNotes: ['SPOUSENAME_UNAVAILABLE'],
  hasText: true, canUnmaskText: true,
  fields: [
    field({}),
    field({ name: 'dateOfBirth', label: 'Date of birth', isPrimaryIdentifier: false, maskedValue: null, status: 'AMBIGUOUS',
      reconciliation: 'CONFLICT', source: null,
      candidates: [{ source: 'VIZ', value: '1990-08-14', status: 'USABLE' }, { source: 'MRZ', value: '1991-08-14', status: 'USABLE' }] }),
  ],
  ...over,
});

const text = (unmasked: boolean) => ({
  resultId: 'r1', unmasked, unmaskedAvailable: true, unmaskedPurgedAt: null, candidates: [], expiresInSeconds: unmasked ? 60 : null,
  notice: unmasked ? 'Recorded.' : 'Identification numbers are masked.',
  pages: [{ side: 'FRONT', lines: [{ order: 0, text: unmasked ? 'T9876543' : 'XXXX6543', score: 0.9, box: [0, 0, 1, 1] }] },
    { side: 'BACK', lines: [{ order: 0, text: 'SAMPLE NAGAR', score: 0.9, box: [0, 0, 1, 1] }] }],
});

describe('OcrDocumentsComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  async function render(over: object = {}) {
    const fixture = TestBed.createComponent(OcrDocumentsComponent);
    fixture.componentRef.setInput('sessionId', ID);
    fixture.detectChanges();
    http.expectOne(LIST).flush([result(over), result({ id: 'old', isCurrent: false })]);
    await fixture.whenStable();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const q = (id: string) => el.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
    const settle = async () => { await fixture.whenStable(); fixture.detectChanges(); };
    return { fixture, el, q, settle, cmp: fixture.componentInstance };
  }

  it('shows current documents with status, provenance and both conflicting readings, and nothing to edit them with', async () => {
    const { el, q } = await render();
    expect(el.querySelectorAll('article').length).toBe(1);
    const dob = el.querySelector('tr[data-field="dateOfBirth"]')!;
    expect(dob.getAttribute('data-status')).toBe('AMBIGUOUS');
    expect(dob.textContent).toContain('printed zone and MRZ differ');
    expect(dob.textContent).toContain('1990-08-14');
    expect(dob.textContent).toContain('1991-08-14');
    expect(q('ocr-field-notes')?.textContent).toContain('SPOUSENAME_UNAVAILABLE');
    expect(el.querySelectorAll('table input, table textarea, table select, [contenteditable]').length).toBe(0);
    expect(q('ocr-text')).toBeNull(); // text is only fetched on request
  });

  it('shows masked text per page on request and unmasked text only with a reason', async () => {
    const { cmp, q, settle, el } = await render();
    q('ocr-text-show')!.click();
    http.expectOne({ method: 'GET', url: TEXT }).flush(text(false));
    await settle();
    expect(el.querySelector('[data-side="FRONT"]')?.textContent).toContain('XXXX6543');
    expect(q('ocr-text')?.textContent).toContain('Address page');
    expect((q('ocr-text-unmask') as HTMLButtonElement).disabled).toBe(true);

    cmp.reason = 'Comparing with the page image';
    const pending = cmp.reveal(cmp.results()[0]);
    const req = http.expectOne({ method: 'POST', url: `${TEXT}/unmask` });
    expect(req.request.body).toEqual({ reason: 'Comparing with the page image' });
    req.flush(text(true));
    await pending;
    await settle();
    expect(el.querySelector('[data-side="FRONT"]')?.textContent).toContain('T9876543');
    cmp.hide();
    await settle();
    expect(q('ocr-text')).toBeNull();
    expect(JSON.stringify({ ...localStorage, ...sessionStorage })).not.toContain('T9876543');
  });

  it('offers no unmasked text once it has been deleted', async () => {
    const { q } = await render({ canUnmaskText: false });
    expect(q('ocr-text-show')).not.toBeNull();
    expect(q('ocr-text-unmask')).toBeNull();
  });

  it('takes document and page definitions from the canonical registry', () => {
    expect(Object.keys(OCR_DOCUMENTS).sort()).toEqual(['AADHAAR', 'DRIVING_LICENSE', 'PAN', 'PASSPORT', 'VOTER_ID']);
    expect(OCR_DOCUMENTS['PASSPORT'].pages?.map((p) => p.mandatory)).toEqual([true, true]);
  });

  it('shows each requirement outcome and relationship check, and says when a reading was not evaluated', async () => {
    const { el } = await render({
      detailRuleset: 'detail-rules/1+TEST',
      detailChecks: [{ rule: 'MRZ_CHECK_DIGITS', fields: ['passportNumber'], outcome: 'INVALID', reason: 'CHECK_DIGIT_FAILED', explanation: 'A check digit failed.' }],
      fields: [field({ mandatory: true, detailOutcome: 'UNCERTAIN', detailReason: 'LOW_CONFIDENCE', detailExplanation: 'Not certain.' }),
        field({ name: 'surname', label: 'Surname' })],
    });
    const cell = (name: string) => el.querySelector(`[data-field="${name}"] [data-testid="ocr-detail"]`)!.textContent!;
    expect(cell('passportNumber')).toContain('UNCERTAIN');
    expect(cell('passportNumber')).toContain('mandatory');
    expect(cell('passportNumber')).toContain('LOW_CONFIDENCE');
    expect(cell('surname')).toContain('not evaluated');
    expect(el.querySelector('[data-testid="ocr-detail-checks"]')!.textContent).toContain('CHECK_DIGIT_FAILED');
    expect(el.textContent).toContain('does not establish that the document is genuine');
  });
});
