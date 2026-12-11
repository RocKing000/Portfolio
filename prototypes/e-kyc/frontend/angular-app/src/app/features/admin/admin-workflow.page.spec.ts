import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { AuthStore } from '../../core/auth/auth.store';
import { errorInterceptor } from '../../core/interceptors/interceptors';
import { WorkflowDefinition, WorkflowValidationReport, WorkflowVersion, WorkflowVersionSummary } from '../../core/models/api.models';
import { AdminWorkflowPage } from './admin-workflow.page';
import { definition, requirement, summary, version } from './workflow-test-data';

const tick = () => new Promise<void>((r) => setTimeout(r, 0));
const B = '/api/workflows';

interface World {
  defs: WorkflowDefinition[];
  versions: WorkflowVersionSummary[];
  detail: Record<string, WorkflowVersion>;
}

/** Seeded legacy default (published v1), as the real API returns it. */
function legacyWorld(): World {
  return { defs: [definition()], versions: [summary()], detail: { 'ver-1': version() } };
}

/** Legacy default plus a second, non-default workflow with a requirement draft and a published version. */
function twoWorkflows(): World {
  const w = legacyWorld();
  w.defs.push(definition({ id: 'def-2', code: 'INDIA_ID', name: 'India ID journey', isDefault: false, publishedVersion: 1, draftVersion: 2, versionCount: 2, description: null }));
  w.versions.push(
    summary({ id: 'ver-3', workflowCode: 'INDIA_ID', workflowName: 'India ID journey', versionNumber: 2, status: 'DRAFT', publishedAt: null, sessionCount: 0 }),
    summary({ id: 'ver-2', workflowCode: 'INDIA_ID', workflowName: 'India ID journey', versionNumber: 1, status: 'PUBLISHED', sessionCount: 0 }),
  );
  const common = { workflowDefinitionId: 'def-2', workflowCode: 'INDIA_ID', workflowName: 'India ID journey', isDefault: false, usesRequirements: true };
  w.detail['ver-2'] = version({ ...common, id: 'ver-2', versionNumber: 1, requirements: [requirement()] });
  w.detail['ver-3'] = version({ ...common, id: 'ver-3', versionNumber: 2, status: 'DRAFT', isEditable: true, publishedAt: null, requirements: [requirement()] });
  return w;
}

describe('AdminWorkflowPage', () => {
  let http: HttpTestingController;
  let admin: ReturnType<typeof signal<boolean>>;

  beforeEach(() => {
    admin = signal(true);
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
        { provide: AuthStore, useValue: { isAdministrator: admin } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const settle = async (f: ComponentFixture<unknown>) => {
    await tick();
    f.detectChanges();
    await tick();
    f.detectChanges();
  };

  async function boot(world: World, asAdmin = true) {
    admin.set(asAdmin);
    const fixture = TestBed.createComponent(AdminWorkflowPage);
    fixture.detectChanges();
    http.expectOne(`${B}/definitions`).flush(world.defs);
    http.expectOne(`${B}/versions`).flush(world.versions);
    await settle(fixture);
    await expectOpen(fixture, world);
    return harness(fixture, world);
  }

  /** Answers the "open version" GET that follows selecting a definition. */
  async function expectOpen(fixture: ComponentFixture<unknown>, world: World) {
    const open = http.match((r) => r.method === 'GET' && /\/api\/workflows\/ver-/.test(r.url));
    for (const r of open) r.flush(world.detail[r.request.url.split('/').pop()!]);
    await settle(fixture);
  }

  function harness(fixture: ComponentFixture<AdminWorkflowPage>, world: World) {
    const el = fixture.nativeElement as HTMLElement;
    const q = (id: string) => el.querySelector<HTMLElement>(`[data-testid="${id}"]`);
    const all = (id: string) => Array.from(el.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
    const click = async (target: HTMLElement | null) => {
      expect(target, 'element to click').not.toBeNull();
      target!.click();
      fixture.detectChanges();
      await settle(fixture);
    };
    const type = (target: HTMLElement | null, value: string) => {
      const input = target as HTMLInputElement;
      input.value = value;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      fixture.detectChanges();
    };
    /** Refresh traffic after a mutation: definitions + versions, then optionally the opened version. */
    const refresh = async (next: Partial<World> = {}) => {
      Object.assign(world, next);
      http.expectOne(`${B}/definitions`).flush(world.defs);
      http.expectOne(`${B}/versions`).flush(world.versions);
      await settle(fixture);
    };
    return { fixture, cmp: fixture.componentInstance, el, q, all, click, type, refresh, world };
  }

  const respond = (req: TestRequest, body: object) => req.flush(body);

  // management screen

  it('lists workflow definitions with the default, published and draft versions', async () => {
    const h = await boot(twoWorkflows());
    const rows = h.all('definition-row');
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('Standard Camera KYC');
    expect(rows[0].textContent).toContain('STANDARD_KYC');
    expect(rows[0].textContent).toContain('Default for new sessions');
    expect(rows[0].textContent).toContain('Published v1');
    expect(rows[1].textContent).toContain('India ID journey');
    expect(rows[1].textContent).toContain('Published v1 · Draft v2');
    expect(rows[1].textContent).not.toContain('Default for new sessions');
    expect(h.all('default-badge')).toHaveLength(1);
  });

  it('opens the default workflow\'s published version and marks it active for new sessions', async () => {
    const h = await boot(legacyWorld());
    expect(h.q('active-badge')!.textContent).toContain('Active for new sessions');
    expect(h.q('mode-note')!.textContent).toContain('Legacy single-document capture');
    expect(h.all('version-row')).toHaveLength(1);
  });

  it('shows only the selected workflow\'s versions and opens its draft first', async () => {
    const h = await boot(twoWorkflows());
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    expect(h.all('version-row').map((r) => r.textContent!.match(/v\d/)![0])).toEqual(['v2', 'v1']);
    expect(h.cmp.version()!.id).toBe('ver-3');
    expect(h.q('not-default-badge')).toBeNull(); // the open version is a draft
    expect(h.q('active-badge')).toBeNull();
  });

  it('marks a published version of a non-default workflow as not the default', async () => {
    const h = await boot(twoWorkflows());
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    await h.click(h.all('version-row')[1]);
    await expectOpen(h.fixture, h.world);
    expect(h.q('not-default-badge')!.textContent).toContain('not the default workflow');
    expect(h.q('active-badge')).toBeNull();
  });

  it('shows an empty state when there are no workflows', async () => {
    admin.set(true);
    const fixture = TestBed.createComponent(AdminWorkflowPage);
    fixture.detectChanges();
    http.expectOne(`${B}/definitions`).flush([]);
    http.expectOne(`${B}/versions`).flush([]);
    await settle(fixture);
    expect(fixture.nativeElement.querySelector('[data-testid="definitions-empty"]')).not.toBeNull();
  });

  it('reports a failed load without crashing', async () => {
    const fixture = TestBed.createComponent(AdminWorkflowPage);
    fixture.detectChanges();
    http.expectOne(`${B}/definitions`).flush({ title: 'Down', code: 'X' }, { status: 503, statusText: 'x' });
    http.expectOne(`${B}/versions`).flush([]);
    await settle(fixture);
    expect(fixture.nativeElement.querySelector('[data-testid="page-message"]')!.textContent).toContain('Down');
  });

  // authorization

  it('hides every administrative control from operators', async () => {
    const w = twoWorkflows();
    const h = await boot(w, false);
    for (const id of ['new-workflow', 'create-draft', 'set-default', 'edit-meta', 'retire', 'clone-draft', 'clone-new', 'publish', 'discard']) {
      expect(h.q(id), id).toBeNull();
    }
    // Operators can still read and validate.
    expect(h.q('validate')).not.toBeNull();
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    expect(h.el.textContent).toContain('Read-only for operators');
    expect(h.q('save-requirements')).toBeNull();
    expect(h.q('add-requirement')).toBeNull();
  });

  // create / clone

  it('creates a new workflow through the API and opens its empty draft without making it the default', async () => {
    const h = await boot(legacyWorld());
    await h.click(h.q('new-workflow'));
    h.type(h.q('wf-code'), 'INDIA_ID');
    h.type(h.q('wf-name'), 'India ID journey');
    await h.click(h.q('wf-submit'));
    const post = http.expectOne((r) => r.method === 'POST' && r.url === B);
    expect(post.request.body).toEqual({ code: 'INDIA_ID', name: 'India ID journey', description: null });
    const created = version({ id: 'ver-9', workflowDefinitionId: 'def-9', workflowCode: 'INDIA_ID', workflowName: 'India ID journey', status: 'DRAFT', isEditable: true, isDefault: false, usesRequirements: true, publishedAt: null });
    respond(post, created);
    await settle(h.fixture);
    h.world.defs.push(definition({ id: 'def-9', code: 'INDIA_ID', name: 'India ID journey', isDefault: false, publishedVersion: null, draftVersion: 1 }));
    h.world.versions.push(summary({ id: 'ver-9', workflowCode: 'INDIA_ID', status: 'DRAFT', publishedAt: null, sessionCount: 0 }));
    h.world.detail['ver-9'] = created;
    await h.refresh();
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.id).toBe('ver-9');
    expect(h.cmp.definitions().find((d) => d.code === 'INDIA_ID')!.isDefault).toBe(false);
    expect(h.cmp.definitions().find((d) => d.code === 'STANDARD_KYC')!.isDefault).toBe(true);
    expect(h.q('page-message')!.textContent).toContain('not the default');
  });

  it('does not call the API for an invalid new-workflow form', async () => {
    const h = await boot(legacyWorld());
    await h.click(h.q('new-workflow'));
    h.type(h.q('wf-code'), '1 bad code');
    await h.click(h.q('wf-submit'));
    http.expectNone((r) => r.method === 'POST');
    expect(h.el.textContent).toContain('Use 3 to 64 letters, digits or underscores');
  });

  it('shows the server\'s message and keeps the form when creation fails (duplicate code)', async () => {
    const h = await boot(legacyWorld());
    await h.click(h.q('new-workflow'));
    h.type(h.q('wf-code'), 'STANDARD_KYC');
    h.type(h.q('wf-name'), 'Duplicate');
    await h.click(h.q('wf-submit'));
    http.expectOne((r) => r.method === 'POST' && r.url === B).flush({ title: 'A workflow with code STANDARD_KYC already exists.', code: 'WORKFLOW_CODE_EXISTS' }, { status: 409, statusText: 'x' });
    await settle(h.fixture);
    expect(h.q('page-message')!.textContent).toContain('already exists');
    expect(h.q('create-panel')).not.toBeNull();
    expect((h.q('wf-code') as HTMLInputElement).value).toBe('STANDARD_KYC');
  });

  it('clones a version into a new draft of the same workflow', async () => {
    const h = await boot(legacyWorld());
    await h.click(h.q('clone-draft'));
    const post = http.expectOne((r) => r.method === 'POST' && r.url === `${B}/ver-1/clone`);
    expect(post.request.body).toEqual({ newCode: null, newName: null, notes: 'Cloned from v1' });
    const draft = version({ id: 'ver-2', versionNumber: 2, status: 'DRAFT', isEditable: true, publishedAt: null, basedOnVersionId: 'ver-1' });
    respond(post, draft);
    await settle(h.fixture);
    h.world.detail['ver-2'] = draft;
    await h.refresh({ versions: [summary({ id: 'ver-2', versionNumber: 2, status: 'DRAFT', publishedAt: null }), summary()], defs: [definition({ draftVersion: 2 })] });
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.id).toBe('ver-2');
    expect(h.q('create-draft')).toBeNull(); // one draft at a time
  });

  it('disables "Clone as new draft" while the workflow already has a draft', async () => {
    const w = twoWorkflows();
    const h = await boot(w);
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    await h.click(h.all('version-row')[1]);
    await expectOpen(h.fixture, h.world);
    expect((h.q('clone-draft') as HTMLButtonElement).disabled).toBe(true);
  });

  it('clones into a new workflow with a new code and keeps it away from the default', async () => {
    const h = await boot(legacyWorld());
    await h.click(h.q('clone-new'));
    h.type(h.q('wf-code'), 'STANDARD_COPY');
    h.type(h.q('wf-name'), 'Standard copy');
    await h.click(h.q('wf-submit'));
    const post = http.expectOne((r) => r.method === 'POST' && r.url === `${B}/ver-1/clone`);
    expect(post.request.body).toEqual({ newCode: 'STANDARD_COPY', newName: 'Standard copy', notes: null });
    const copy = version({ id: 'ver-5', workflowDefinitionId: 'def-5', workflowCode: 'STANDARD_COPY', workflowName: 'Standard copy', status: 'DRAFT', isEditable: true, isDefault: false, publishedAt: null });
    respond(post, copy);
    await settle(h.fixture);
    h.world.defs.push(definition({ id: 'def-5', code: 'STANDARD_COPY', name: 'Standard copy', isDefault: false, publishedVersion: null, draftVersion: 1 }));
    h.world.versions.push(summary({ id: 'ver-5', workflowCode: 'STANDARD_COPY', status: 'DRAFT', publishedAt: null }));
    h.world.detail['ver-5'] = copy;
    await h.refresh();
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.definitions().filter((d) => d.isDefault).map((d) => d.code)).toEqual(['STANDARD_KYC']);
  });

  it('creates a draft for the selected workflow definition', async () => {
    const w = twoWorkflows();
    w.versions = w.versions.filter((v) => v.id !== 'ver-3');
    w.defs[1] = { ...w.defs[1], draftVersion: null };
    const h = await boot(w);
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    await h.click(h.q('create-draft'));
    const post = http.expectOne((r) => r.method === 'POST' && r.url === `${B}/drafts`);
    expect(post.request.body).toMatchObject({ workflowDefinitionId: 'def-2' });
    post.flush(w.detail['ver-3']);
    await settle(h.fixture);
    h.world.versions.unshift(summary({ id: 'ver-3', workflowCode: 'INDIA_ID', versionNumber: 2, status: 'DRAFT', publishedAt: null }));
    await h.refresh();
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.id).toBe('ver-3');
  });

  // retire and default confirmations

  it('asks for confirmation before retiring and sends nothing until confirmed', async () => {
    const h = await boot(legacyWorld());
    await h.click(h.q('retire'));
    expect(h.q('confirmation')!.textContent).toContain('Retire Standard Camera KYC v1?');
    expect(h.q('confirmation')!.textContent).toContain('new sessions cannot be started until another version is published');
    http.expectNone((r) => r.url.endsWith('/retire'));
    await h.click(h.q('confirm-cancel'));
    expect(h.q('confirmation')).toBeNull();
    http.expectNone((r) => r.url.endsWith('/retire'));

    await h.click(h.q('retire'));
    await h.click(h.q('confirm-ok'));
    const post = http.expectOne((r) => r.method === 'POST' && r.url === `${B}/ver-1/retire`);
    const retired = version({ status: 'RETIRED' });
    respond(post, retired);
    await settle(h.fixture);
    h.world.detail['ver-1'] = retired;
    await h.refresh({ versions: [summary({ status: 'RETIRED' })], defs: [definition({ publishedVersion: null })] });
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.status).toBe('RETIRED');
    expect(h.q('retire')).toBeNull();
    expect(h.q('active-badge')).toBeNull();
  });

  it('does not offer Retire for drafts or already-retired versions', async () => {
    const w = twoWorkflows();
    const h = await boot(w);
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.status).toBe('DRAFT');
    expect(h.q('retire')).toBeNull();
  });

  it('keeps the old default until the backend confirms a change of default, after an explicit confirmation', async () => {
    const h = await boot(twoWorkflows());
    const row = h.all('definition-row')[1];
    await h.click(row.querySelector('[data-testid="set-default"]'));
    expect(h.q('confirmation')!.textContent).toContain('Make "India ID journey" the default workflow?');
    expect(h.q('confirmation')!.textContent).toContain('does not publish anything');
    http.expectNone((r) => r.url.includes('/default'));
    expect(h.cmp.definitions().find((d) => d.isDefault)!.code).toBe('STANDARD_KYC');

    await h.click(h.q('confirm-ok'));
    const post = http.expectOne((r) => r.method === 'POST' && r.url === `${B}/definitions/def-2/default`);
    // Backend has not answered yet: the screen still shows the old default.
    expect(h.cmp.definitions().find((d) => d.isDefault)!.code).toBe('STANDARD_KYC');
    respond(post, definition({ id: 'def-2', code: 'INDIA_ID', isDefault: true }));
    await settle(h.fixture);
    await h.refresh({ defs: [definition({ isDefault: false }), definition({ id: 'def-2', code: 'INDIA_ID', name: 'India ID journey', isDefault: true, publishedVersion: 1, draftVersion: 2 })] });
    expect(h.cmp.definitions().filter((d) => d.isDefault).map((d) => d.code)).toEqual(['INDIA_ID']);
    expect(h.q('page-message')!.textContent).toContain('is now the default workflow');
  });

  it('leaves the default unchanged when the backend refuses the change', async () => {
    const h = await boot(twoWorkflows());
    await h.click(h.all('definition-row')[1].querySelector('[data-testid="set-default"]'));
    await h.click(h.q('confirm-ok'));
    http.expectOne((r) => r.url.endsWith('/definitions/def-2/default')).flush({ title: 'Publish a version before making the workflow the default.', code: 'NO_PUBLISHED_VERSION' }, { status: 409, statusText: 'x' });
    await settle(h.fixture);
    expect(h.q('page-message')!.textContent).toContain('Publish a version');
    expect(h.cmp.definitions().find((d) => d.isDefault)!.code).toBe('STANDARD_KYC');
  });

  it('disables "Set as default" for a workflow with nothing published', async () => {
    const w = twoWorkflows();
    w.defs[1] = { ...w.defs[1], publishedVersion: null };
    const h = await boot(w);
    expect((h.all('definition-row')[1].querySelector('[data-testid="set-default"]') as HTMLButtonElement).disabled).toBe(true);
    expect(h.all('definition-row')[0].querySelector('[data-testid="set-default"]')).toBeNull(); // already the default
  });

  // validation and publishing

  async function openDraft(world = twoWorkflows()) {
    const h = await boot(world);
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    return h;
  }

  const invalid: WorkflowValidationReport = {
    isValid: false,
    errors: [{ field: 'requirements[0].sides', message: 'The first side must be FRONT and mandatory.' }, { field: 'requirements', message: 'At least one requirement must be mandatory.' }],
    warnings: [{ field: 'DOCUMENT_VERIFICATION.isEnabled', message: 'Document Verification is disabled.' }],
  };

  it('shows the server\'s validation errors and warnings, naming the requirement', async () => {
    const h = await openDraft();
    await h.click(h.q('validate'));
    http.expectOne((r) => r.method === 'POST' && r.url === `${B}/ver-3/validate`).flush(invalid);
    await settle(h.fixture);
    expect(h.q('validation-report')!.textContent).toContain('Validation failed');
    const errors = h.q('validation-errors')!.textContent!;
    expect(errors).toContain('Aadhaar card (AADHAAR_ID)');
    expect(errors).toContain('The first side must be FRONT and mandatory.');
    expect(errors).toContain('At least one requirement must be mandatory.');
    expect(h.q('validation-warnings')!.textContent).toContain('Document Verification is disabled.');
    expect((h.q('publish') as HTMLButtonElement).disabled).toBe(true);
  });

  it('shows a passing report', async () => {
    const h = await openDraft();
    await h.click(h.q('validate'));
    http.expectOne((r) => r.url === `${B}/ver-3/validate`).flush({ isValid: true, errors: [], warnings: [] });
    await settle(h.fixture);
    expect(h.q('validation-report')!.textContent).toContain('Validation passed');
    expect(h.q('validation-report')!.textContent).toContain('No problems found.');
    expect((h.q('publish') as HTMLButtonElement).disabled).toBe(false);
  });

  it('never publishes when the server reports the draft invalid', async () => {
    const h = await openDraft();
    await h.click(h.q('publish'));
    http.expectOne((r) => r.method === 'POST' && r.url === `${B}/ver-3/validate`).flush(invalid);
    await settle(h.fixture);
    http.expectNone((r) => r.url.endsWith('/publish'));
    expect(h.q('page-message')!.textContent).toContain('Not published');
    expect(h.q('validation-errors')).not.toBeNull();
    expect(h.cmp.version()!.status).toBe('DRAFT');
  });

  it('publishes after a passing server validation, refreshes state and does not touch the default', async () => {
    const h = await openDraft();
    await h.click(h.q('publish'));
    http.expectOne((r) => r.url === `${B}/ver-3/validate`).flush({ isValid: true, errors: [], warnings: [] });
    await settle(h.fixture);
    const post = http.expectOne((r) => r.method === 'POST' && r.url === `${B}/ver-3/publish`);
    const published = version({ ...h.world.detail['ver-3'], status: 'PUBLISHED', isEditable: false, publishedAt: '2026-12-06T12:00:00Z' });
    respond(post, published);
    await settle(h.fixture);
    h.world.detail['ver-3'] = published;
    await h.refresh({
      versions: h.world.versions.map((v) => (v.id === 'ver-3' ? { ...v, status: 'PUBLISHED' as const } : v.id === 'ver-2' ? { ...v, status: 'RETIRED' as const } : v)),
      defs: [definition(), definition({ id: 'def-2', code: 'INDIA_ID', name: 'India ID journey', isDefault: false, publishedVersion: 2, draftVersion: null })],
    });
    await expectOpen(h.fixture, h.world);
    http.expectNone((r) => r.url.includes('/default'));
    expect(h.cmp.version()!.status).toBe('PUBLISHED');
    expect(h.q('publish')).toBeNull();
    expect(h.cmp.definitions().filter((d) => d.isDefault).map((d) => d.code)).toEqual(['STANDARD_KYC']);
    expect(h.q('page-message')!.textContent).toContain('not used by new sessions until you set');
    expect(h.q('not-default-badge')).not.toBeNull();
  });

  it('explains on screen that publishing and choosing the default are separate actions', async () => {
    const h = await openDraft();
    expect(h.q('publish-note')!.textContent).toContain('does not change which workflow new sessions use');
  });

  it('blocks publishing while requirement edits are unsaved', async () => {
    const h = await openDraft();
    h.cmp.requirementsDirty.set(true);
    await h.click(h.q('publish'));
    http.expectNone((r) => r.url.endsWith('/validate') || r.url.endsWith('/publish'));
    expect(h.q('page-message')!.textContent).toContain('Save or reset your document requirement changes');
  });

  it('keeps the draft and the unsaved requirement edits when publishing fails on the server', async () => {
    const h = await openDraft();
    h.type(h.q('req-name'), 'Edited but unsaved');
    h.cmp.requirementsDirty.set(false); // saved edits only: simulate a server-side publish rejection
    await h.click(h.q('publish'));
    http.expectOne((r) => r.url === `${B}/ver-3/validate`).flush({ isValid: true, errors: [], warnings: [] });
    await settle(h.fixture);
    http.expectOne((r) => r.url === `${B}/ver-3/publish`).flush({ title: 'Validation failed', code: 'VALIDATION_FAILED' }, { status: 400, statusText: 'x' });
    await settle(h.fixture);
    expect(h.q('page-message')!.textContent).toContain('Validation failed');
    expect(h.cmp.version()!.status).toBe('DRAFT');
    expect((h.q('req-name') as HTMLInputElement).value).toBe('Edited but unsaved');
  });

  it('discards a stale validation result as soon as requirements are edited', async () => {
    const h = await openDraft();
    await h.click(h.q('validate'));
    http.expectOne((r) => r.url === `${B}/ver-3/validate`).flush(invalid);
    await settle(h.fixture);
    expect((h.q('publish') as HTMLButtonElement).disabled).toBe(true);
    h.type(h.q('req-name'), 'Fixing it');
    expect(h.q('validation-report')).toBeNull();
    expect((h.q('publish') as HTMLButtonElement).disabled).toBe(false);
  });

  it('clears a previous validation result when requirements are saved', async () => {
    const h = await openDraft();
    await h.click(h.q('validate'));
    http.expectOne((r) => r.url === `${B}/ver-3/validate`).flush({ isValid: true, errors: [], warnings: [] });
    await settle(h.fixture);
    expect(h.q('validation-report')).not.toBeNull();
    h.type(h.q('req-name'), 'Changed');
    await h.click(h.q('save-requirements'));
    const put = http.expectOne((r) => r.method === 'PUT' && r.url === `${B}/ver-3/requirements`);
    respond(put, { ...h.world.detail['ver-3'], requirements: [requirement({ name: 'Changed' })] });
    await settle(h.fixture);
    expect(h.q('validation-report')).toBeNull();
    expect(h.q('page-message')!.textContent).toContain('Validate before publishing');
  });

  // version safety and stations

  it('makes published versions read-only: no publish, no requirement or station editing, but clone is offered', async () => {
    const w = twoWorkflows();
    const h = await boot(w);
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    await h.click(h.all('version-row')[1]); // published v1
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.status).toBe('PUBLISHED');
    expect(h.q('publish')).toBeNull();
    expect(h.q('save-requirements')).toBeNull();
    expect(h.q('add-requirement')).toBeNull();
    expect(h.q('save-station')).toBeNull();
    expect((h.q('req-name') as HTMLInputElement).disabled).toBe(true);
    expect(h.el.textContent).toContain('Published and retired versions are immutable');
    expect(h.q('clone-new')).not.toBeNull();
  });

  it('editing a draft requirement does not change the published version\'s data on screen', async () => {
    const w = twoWorkflows();
    const h = await boot(w);
    await h.click(h.all('definition-row')[1].querySelector('button.def-open'));
    await expectOpen(h.fixture, h.world);
    h.type(h.q('req-name'), 'Draft only change');
    await h.click(h.all('version-row')[1]); // switch to published v1
    await expectOpen(h.fixture, h.world);
    expect((h.q('req-name') as HTMLInputElement).value).toBe('Aadhaar card');
    expect(h.world.detail['ver-2'].requirements[0].name).toBe('Aadhaar card');
  });

  it('keeps the six fixed stations: no add, remove, rename-identity or reorder controls', async () => {
    const h = await openDraft();
    expect(h.cmp.metroStations().map((s) => s.sequence)).toEqual([1, 2, 3, 4, 5, 6]);
    expect(h.cmp.version()!.stations.map((s) => s.key)).toEqual([
      'SESSION_INITIALIZATION', 'DOCUMENT_CAPTURE', 'DOCUMENT_VERIFICATION', 'SELFIE_CAPTURE', 'BIOMETRIC_VERIFICATION', 'VERIFICATION_RESULT',
    ]);
    expect(h.el.textContent).toContain('cannot be added, removed, renamed or reordered');
    expect(h.q('add-station')).toBeNull();
    expect(h.q('remove-station')).toBeNull();
    expect(h.el.querySelector('input[formcontrolname="key"], input[formcontrolname="sequence"]')).toBeNull();
  });

  it('keeps the existing station settings editable: saving a station sends the existing contract', async () => {
    const h = await openDraft();
    h.cmp.selectStation('DOCUMENT_VERIFICATION');
    h.fixture.detectChanges();
    h.cmp.form.controls.maxRetries.setValue(3);
    h.cmp.form.markAsDirty();
    h.fixture.detectChanges();
    await h.click(h.q('save-station'));
    const put = http.expectOne((r) => r.method === 'PUT' && r.url === `${B}/ver-3/stations/DOCUMENT_VERIFICATION`);
    expect(put.request.body).toMatchObject({ maxRetries: 3, ocrEnabled: true, captureType: 'NONE' });
    respond(put, { ...h.world.detail['ver-3'].stations[2], maxRetries: 3 });
    await settle(h.fixture);
    expect(h.cmp.version()!.stations[2].maxRetries).toBe(3);
  });

  it('shows the requirement editor only inside the Document Capture station, not on Document Verification', async () => {
    const h = await openDraft();
    expect(h.el.querySelector('app-workflow-requirements-editor')).not.toBeNull();
    h.cmp.selectStation('DOCUMENT_VERIFICATION');
    h.fixture.detectChanges();
    expect(h.el.querySelector('app-workflow-requirements-editor')).toBeNull();
  });

  it('notes that "Require back side" is ignored once document requirements are configured', async () => {
    const h = await openDraft();
    expect(h.el.textContent).toContain('ignored while document requirements are configured');
  });

  it('keeps the seeded legacy workflow manageable: draftable, valid, no requirement rows', async () => {
    const h = await boot(legacyWorld());
    expect(h.cmp.version()!.usesRequirements).toBe(false);
    expect(h.q('legacy-notice')).not.toBeNull();
    expect(h.q('create-draft')).not.toBeNull();
    await h.click(h.q('validate'));
    http.expectOne((r) => r.url === `${B}/ver-1/validate`).flush({ isValid: true, errors: [], warnings: [{ field: 'requirements', message: 'This version uses legacy single-document capture (no document requirements).' }] });
    await settle(h.fixture);
    expect(h.q('validation-warnings')!.textContent).toContain('legacy single-document capture');
  });

  it('discards a draft only after confirmation', async () => {
    const h = await openDraft();
    await h.click(h.q('discard'));
    expect(h.q('confirmation')!.textContent).toContain('Discard draft v2?');
    http.expectNone((r) => r.method === 'DELETE');
    await h.click(h.q('confirm-ok'));
    http.expectOne((r) => r.method === 'DELETE' && r.url === `${B}/ver-3`).flush(null, { status: 204, statusText: 'No Content' });
    await settle(h.fixture);
    h.world.versions = h.world.versions.filter((v) => v.id !== 'ver-3');
    await h.refresh({ defs: [definition(), definition({ id: 'def-2', code: 'INDIA_ID', name: 'India ID journey', isDefault: false, publishedVersion: 1, draftVersion: null })] });
    await expectOpen(h.fixture, h.world);
    expect(h.cmp.version()!.status).toBe('PUBLISHED');
  });
});
