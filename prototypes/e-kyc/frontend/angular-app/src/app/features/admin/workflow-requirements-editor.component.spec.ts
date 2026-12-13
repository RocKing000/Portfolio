import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { errorInterceptor } from '../../core/interceptors/interceptors';
import { SetRequirementsRequest, WorkflowVersion } from '../../core/models/api.models';
import { requirement, version } from './workflow-test-data';
import { DOCUMENT_TYPES, WorkflowRequirementsEditorComponent } from './workflow-requirements-editor.component';

const tick = () => new Promise<void>((r) => setTimeout(r, 0));

describe('WorkflowRequirementsEditorComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(withInterceptors([errorInterceptor])), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function render(v: WorkflowVersion, canEdit = true) {
    const fixture = TestBed.createComponent(WorkflowRequirementsEditorComponent);
    fixture.componentRef.setInput('version', v);
    fixture.componentRef.setInput('canEdit', canEdit);
    fixture.detectChanges();
    return harness(fixture);
  }

  function harness(fixture: ComponentFixture<WorkflowRequirementsEditorComponent>) {
    const el = fixture.nativeElement as HTMLElement;
    const all = (id: string) => Array.from(el.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
    const q = (id: string) => el.querySelector<HTMLElement>(`[data-testid="${id}"]`);
    const type = (target: HTMLElement | null, value: string) => {
      const input = target as HTMLInputElement;
      input.value = value;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      fixture.detectChanges();
    };
    const choose = (target: HTMLElement | null, value: string) => {
      const select = target as HTMLSelectElement;
      select.value = value;
      select.dispatchEvent(new Event('change', { bubbles: true }));
      fixture.detectChanges();
    };
    const check = (target: HTMLElement | null, on: boolean) => {
      const box = target as HTMLInputElement;
      box.checked = on;
      box.dispatchEvent(new Event('change', { bubbles: true }));
      fixture.detectChanges();
    };
    const click = (target: HTMLElement | null) => {
      target!.click();
      fixture.detectChanges();
    };
    return { fixture, cmp: fixture.componentInstance, el, all, q, type, choose, check, click };
  }

  const draft = (partial: Partial<WorkflowVersion> = {}) =>
    version({ status: 'DRAFT', isEditable: true, isDefault: false, usesRequirements: true, ...partial });

  async function save(h: ReturnType<typeof harness>, response: WorkflowVersion | null = null, failure?: { status: number; body: object }) {
    h.click(h.q('save-requirements'));
    const req = http.expectOne((r) => r.method === 'PUT' && r.url.endsWith('/requirements'));
    const body = req.request.body as SetRequirementsRequest;
    if (failure) req.flush(failure.body, { status: failure.status, statusText: 'err' });
    else req.flush(response ?? draft());
    await tick();
    h.fixture.detectChanges();
    return body;
  }

  it('shows an empty state and the "not active yet" notice for a draft without requirements', () => {
    const h = render(draft());
    expect(h.q('requirements-empty')).not.toBeNull();
    expect(h.q('stage-notice')!.textContent).toContain('not active yet');
    expect(h.all('req-card')).toHaveLength(0);
    expect(h.q('add-requirement')).not.toBeNull();
  });

  it('offers exactly the backend document types and never ANY_SUPPORTED for new configuration', () => {
    expect(DOCUMENT_TYPES.map((t) => t.value)).toEqual(['AADHAAR', 'PAN', 'PASSPORT', 'DRIVING_LICENSE', 'VOTER_ID']);
    const h = render(draft());
    h.click(h.q('add-requirement'));
    const options = Array.from((h.q('req-type') as HTMLSelectElement).options).map((o) => o.value);
    expect(options).toEqual(['AADHAAR', 'PAN', 'PASSPORT', 'DRIVING_LICENSE', 'VOTER_ID']);
  });

  it('shows ANY_SUPPORTED only when an existing legacy-compatible requirement already has it', () => {
    const legacy = requirement({ key: 'ANY_ID', name: 'Any document', documentType: 'ANY_SUPPORTED', ocrProfile: 'ANY_SUPPORTED' });
    const h = render(draft({ requirements: [legacy] }));
    const options = Array.from((h.q('req-type') as HTMLSelectElement).options).map((o) => o.value);
    expect(options[0]).toBe('ANY_SUPPORTED');
  });

  it('adds a requirement with sensible defaults and saves the exact server contract', async () => {
    const h = render(draft());
    h.click(h.q('add-requirement'));
    expect(h.all('req-card')).toHaveLength(1);
    expect(h.cmp.dirty()).toBe(true);
    const body = await save(h);
    expect(body.requirements).toEqual([
      {
        key: 'AADHAAR_ID', name: 'Aadhaar', documentType: 'AADHAAR', isRequired: true, displayOrder: 1, instructions: null,
        alternativeGroup: null, minOcrConfidence: null, minImageQuality: null, recaptureAllowed: true, maxAttempts: 2,
        ocrProfile: 'AADHAAR', requiredFields: [], validationPolicy: 'STANDARD',
        sides: [
          { sideKey: 'FRONT', label: 'Front', instruction: null, sequence: 1, isRequired: true },
          { sideKey: 'BACK', label: 'Back', instruction: null, sequence: 2, isRequired: true },
        ],
      },
    ]);
  });

  it('saves name, key, instructions and optional/required edits', async () => {
    const h = render(draft({ requirements: [requirement()] }));
    h.type(h.q('req-key'), 'aadhaar_main');
    h.type(h.q('req-name'), 'Aadhaar (primary)');
    h.type(h.q('req-instructions'), 'Hold the card flat.');
    h.check(h.q('req-required'), false);
    expect(h.q('req-card')!.textContent).toContain('Optional');
    const body = await save(h);
    expect(body.requirements[0]).toMatchObject({ key: 'AADHAAR_MAIN', name: 'Aadhaar (primary)', instructions: 'Hold the card flat.', isRequired: false });
  });

  it('switching the document type replaces the sides with that type\'s sides and uses its OCR profile', async () => {
    const h = render(draft({ requirements: [requirement()] }));
    h.choose(h.q('req-type'), 'PASSPORT');
    expect(h.all('side-row')).toHaveLength(2); // the address page is mandatory too
    const keyOptions = Array.from((h.q('side-key') as HTMLSelectElement).options).map((o) => o.value);
    expect(keyOptions).toEqual(['INFO_PAGE']); // ADDRESS_PAGE is taken by the second row
    const body = await save(h);
    expect(body.requirements[0].ocrProfile).toBe('PASSPORT');
    expect(body.requirements[0].sides.map((s) => s.sideKey)).toEqual(['INFO_PAGE', 'ADDRESS_PAGE']);
  });

  it('turning recapture off forces a single attempt and disables the attempts field', async () => {
    const h = render(draft({ requirements: [requirement({ maxAttempts: 4 })] }));
    h.check(h.q('req-recapture'), false);
    expect((h.q('req-attempts') as HTMLInputElement).disabled).toBe(true);
    const body = await save(h);
    expect(body.requirements[0]).toMatchObject({ recaptureAllowed: false, maxAttempts: 1 });
  });

  it('saves attempts, validation policy and minimum quality settings (blank means station default)', async () => {
    const h = render(draft({ requirements: [requirement()] }));
    h.type(h.q('req-attempts'), '3');
    h.choose(h.q('req-policy'), 'ALWAYS_MANUAL_REVIEW');
    h.type(h.q('req-min-ocr'), '0.85');
    let body = await save(h);
    expect(body.requirements[0]).toMatchObject({ maxAttempts: 3, validationPolicy: 'ALWAYS_MANUAL_REVIEW', minOcrConfidence: 0.85, minImageQuality: null });

    h.type(h.q('req-min-quality'), '0.6');
    h.type(h.q('req-min-ocr'), '');
    body = await save(h);
    expect(body.requirements[0]).toMatchObject({ minOcrConfidence: null, minImageQuality: 0.6 });
  });

  it('orders requirements by position and derives displayOrder from it', async () => {
    const a = requirement({ key: 'AADHAAR_ID', name: 'Aadhaar card', displayOrder: 1 });
    const p = requirement({
      key: 'PAN_ID', name: 'PAN card', documentType: 'PAN', ocrProfile: 'PAN', displayOrder: 2,
      sides: [{ sideKey: 'FRONT', label: 'Front', instruction: null, sequence: 1, isRequired: true }],
    });
    const h = render(draft({ requirements: [a, p] }));
    expect((h.all('req-up')[0] as HTMLButtonElement).disabled).toBe(true);
    expect((h.all('req-down')[1] as HTMLButtonElement).disabled).toBe(true);
    h.click(h.all('req-up')[1]);
    const body = await save(h);
    expect(body.requirements.map((r) => [r.key, r.displayOrder])).toEqual([['PAN_ID', 1], ['AADHAAR_ID', 2]]);
  });

  it('removes a requirement', async () => {
    const h = render(draft({ requirements: [requirement(), requirement({ key: 'DL_ID', name: 'Driving licence', documentType: 'DRIVING_LICENSE', ocrProfile: 'DRIVING_LICENSE', displayOrder: 2 })] }));
    h.click(h.all('req-remove')[0]);
    expect(h.all('req-card')).toHaveLength(1);
    const body = await save(h);
    expect(body.requirements.map((r) => r.key)).toEqual(['DL_ID']);
  });

  it('adds, edits, orders and removes sides; the primary side stays first, mandatory and un-removable when alone', async () => {
    const one = requirement({ documentType: 'PAN', ocrProfile: 'PAN', key: 'PAN_ID', sides: [{ sideKey: 'FRONT', label: 'Front', instruction: null, sequence: 1, isRequired: true }] });
    const h = render(draft({ requirements: [one] }));
    expect((h.q('side-remove') as HTMLButtonElement).disabled).toBe(true); // the only side
    expect((h.q('side-required') as HTMLInputElement).disabled).toBe(true); // primary is always required
    h.click(h.q('add-side'));
    expect(h.all('side-row')).toHaveLength(2);
    expect((h.q('add-side') as HTMLButtonElement).disabled).toBe(true); // no unused side keys left
    h.type(h.all('side-label')[1], 'Back of card');
    h.type(h.all('side-instruction')[1], 'Show the signature panel');
    const body = await save(h);
    expect(body.requirements[0].sides).toEqual([
      { sideKey: 'FRONT', label: 'Front', instruction: null, sequence: 1, isRequired: true },
      { sideKey: 'BACK', label: 'Back of card', instruction: 'Show the signature panel', sequence: 2, isRequired: false },
    ]);
    h.click(h.all('side-remove')[1]);
    expect(h.all('side-row')).toHaveLength(1);
  });

  it('keeps each side independent: optional second side, own label and requirement flag', async () => {
    const h = render(draft({ requirements: [requirement({ key: 'DL_ID', name: 'Driving licence', documentType: 'DRIVING_LICENSE', ocrProfile: 'DRIVING_LICENSE' })] }));
    h.check(h.all('side-required')[1], false);
    h.type(h.all('side-label')[0], 'Photo side');
    const body = await save(h);
    expect(body.requirements[0].sides.map((s) => [s.sideKey, s.label, s.isRequired])).toEqual([['FRONT', 'Photo side', true], ['BACK', 'Back', false]]);
  });

  it('does not let an Aadhaar back be made optional, even for a stored front-and-optional-back requirement', async () => {
    const stored = requirement();
    const h = render(draft({ requirements: [{ ...stored, sides: stored.sides.map((s) => ({ ...s, isRequired: s.sideKey === 'FRONT' })) }] }));
    expect((h.all('side-required')[1] as HTMLInputElement).disabled).toBe(true);
    h.type(h.all('side-label')[0], 'Photo side');
    const body = await save(h);
    expect(body.requirements[0].sides.map((s) => [s.sideKey, s.isRequired])).toEqual([['FRONT', true], ['BACK', true]]);
  });

  it('describes alternative groups and warns about a group with a single member', async () => {
    const aadhaar = requirement({ alternativeGroup: 'PROOF' });
    const passport = requirement({
      key: 'PASSPORT_ID', name: 'Passport', documentType: 'PASSPORT', ocrProfile: 'PASSPORT', displayOrder: 2, alternativeGroup: null,
      sides: [{ sideKey: 'INFO_PAGE', label: 'Photo page', instruction: null, sequence: 1, isRequired: true }],
    });
    const h = render(draft({ requirements: [aadhaar, passport] }));
    const summary = () => h.q('group-summary')!.textContent!;
    expect(summary()).toContain('PROOF');
    expect(summary()).toContain('A group needs at least two requirements');
    h.type(h.all('req-group')[1], 'proof');
    expect(summary()).toContain('Aadhaar card OR Passport');
    expect(summary()).toContain('Completing one of them satisfies the group');
    expect(summary()).not.toContain('needs at least two');
    const body = await save(h);
    expect(body.requirements.map((r) => r.alternativeGroup)).toEqual(['PROOF', 'PROOF']);
  });

  it('does not offer arbitrary conditions: only the group name field exists', () => {
    const h = render(draft({ requirements: [requirement()] }));
    expect(h.el.textContent).not.toMatch(/condition|expression|script|if .* then/i);
  });

  it('shows required fields read-only with the catalogue limitation and preserves them on save', async () => {
    const h = render(draft({ requirements: [requirement({ requiredFields: ['name', 'date_of_birth'] })] }));
    const box = h.q('req-required-fields')!;
    expect(box.textContent).toContain('date_of_birth');
    expect(box.textContent).toContain('not validated against the OCR field catalogue');
    expect(box.querySelector('input')).toBeNull();
    h.type(h.q('req-name'), 'Aadhaar changed');
    const body = await save(h);
    expect(body.requirements[0].requiredFields).toEqual(['name', 'date_of_birth']);
  });

  it('emits the server version after a successful save and clears the dirty flag', async () => {
    const h = render(draft());
    const emitted: WorkflowVersion[] = [];
    h.cmp.saved.subscribe((v) => emitted.push(v));
    h.click(h.q('add-requirement'));
    const saved = draft({ requirements: [requirement()] });
    await save(h, saved);
    expect(emitted).toEqual([saved]);
    expect(h.cmp.dirty()).toBe(false);
  });

  it('keeps every unsaved edit and shows the server\'s message when a save fails', async () => {
    const h = render(draft({ requirements: [requirement()] }));
    h.type(h.q('req-name'), 'Edited name');
    await save(h, null, { status: 400, body: { title: 'Validation failed', code: 'VALIDATION_FAILED', errors: { 'requirements.key': ['Key is duplicated.'] } } });
    expect(h.q('requirements-error')!.textContent).toContain('Validation failed');
    expect(h.q('requirements-error')!.textContent).toContain('Key is duplicated.');
    expect((h.q('req-name') as HTMLInputElement).value).toBe('Edited name');
    expect(h.cmp.dirty()).toBe(true);
    expect((h.q('save-requirements') as HTMLButtonElement).disabled).toBe(false);
  });

  it('reset discards local edits and restores the saved requirements', () => {
    const h = render(draft({ requirements: [requirement()] }));
    h.type(h.q('req-name'), 'Something else');
    h.click(h.q('reset-requirements'));
    expect((h.q('req-name') as HTMLInputElement).value).toBe('Aadhaar card');
    expect(h.cmp.dirty()).toBe(false);
  });

  it('does not discard unsaved edits when unrelated parts of the version change', () => {
    const base = draft({ requirements: [requirement()] });
    const h = render(base);
    h.type(h.q('req-name'), 'Unsaved name');
    // Same requirements array, different station data (as after saving a station).
    h.fixture.componentRef.setInput('version', { ...base, stations: base.stations.map((s) => ({ ...s, title: 'Changed' })) });
    h.fixture.detectChanges();
    expect((h.q('req-name') as HTMLInputElement).value).toBe('Unsaved name');
  });

  it('is read-only for published versions and for non-administrators', () => {
    const published = version({ usesRequirements: true, requirements: [requirement()] });
    const h = render(published, false);
    expect(h.q('add-requirement')).toBeNull();
    expect(h.q('save-requirements')).toBeNull();
    expect(h.q('req-remove')).toBeNull();
    expect(h.q('add-side')).toBeNull();
    expect((h.q('req-name') as HTMLInputElement).disabled).toBe(true);
    expect((h.q('req-type') as HTMLSelectElement).disabled).toBe(true);
  });

  it('cannot add more requirements than the backend allows', () => {
    const many = Array.from({ length: 8 }, (_, i) => requirement({ key: `DOC_${i}`, displayOrder: i + 1 }));
    const h = render(draft({ requirements: many }));
    expect((h.q('add-requirement') as HTMLButtonElement).disabled).toBe(true);
  });

  it('keeps the legacy version on the legacy path until an administrator confirms the switch', () => {
    const h = render(draft({ usesRequirements: false }));
    expect(h.q('legacy-notice')).not.toBeNull();
    expect(h.q('add-requirement')).toBeNull();
    h.click(h.q('enable-requirements'));
    expect(h.q('confirm-switch')).not.toBeNull();
    expect(h.q('add-requirement')).toBeNull(); // still nothing changed
    h.click(h.q('confirm-switch'));
    expect(h.q('legacy-notice')).toBeNull();
    expect(h.q('add-requirement')).not.toBeNull();
    expect(h.cmp.dirty()).toBe(true);
  });

  it('shows no switch control on a published legacy version', () => {
    const h = render(version({ usesRequirements: false }), false);
    expect(h.q('legacy-notice')).not.toBeNull();
    expect(h.q('enable-requirements')).toBeNull();
  });
});
