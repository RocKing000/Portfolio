// Browser test for the Phase 5 admin workflow editor (stage 3). No camera is involved.
//   cd tests/system && node workflow-editor.e2e.mjs        (the stack must be running in its default configuration)
// It creates one throw-away workflow (code E2E_<timestamp>), configures Aadhaar-or-passport plus PAN, validates, publishes,
// clones, discards and retires it. It never makes it the default and never changes the default workflow, a running session,
// a review record or any evidence. The leftover is one retired E2E_* workflow definition (workflow definitions cannot be deleted).
import { chromium } from 'playwright-core';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const BASE = process.env.EKYC_UI_URL ?? 'http://localhost:4200';
const API = process.env.EKYC_API_URL ?? 'http://localhost:5080';
const artifacts = join(here, 'artifacts');
mkdirSync(artifacts, { recursive: true });

function adminCredentials() {
  if (process.env.EKYC_ADMIN_USER && process.env.EKYC_ADMIN_PASSWORD) return [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
  const file = join(root, '.local', 'dev-credentials.txt');
  const m = (existsSync(file) ? [...readFileSync(file, 'utf8').matchAll(/^(\S+) \/ (\S+)\s+\(role: Administrator\)/gm)] : []).at(-1);
  if (!m) throw new Error('Admin credentials not found (set EKYC_ADMIN_USER / EKYC_ADMIN_PASSWORD)');
  return [m[1], m[2]];
}

const results = [];
async function step(name, fn) {
  const t = Date.now();
  try {
    await fn();
    results.push({ name, ok: true });
    console.log(`  ✔ ${name} (${Date.now() - t} ms)`);
  } catch (e) {
    results.push({ name, ok: false, error: e.message });
    console.log(`  ✘ ${name}\n    ${e.message.split('\n').slice(0, 8).join('\n    ')}`);
    throw e;
  }
}

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({ channel, headless: !process.env.HEADED });
const page = await (await browser.newContext({ viewport: { width: 1440, height: 1100 } })).newPage();
const code = `E2E_${Date.now()}`;
const tid = (id) => page.locator(`[data-testid="${id}"]`);
const card = (i) => page.locator('[data-testid="req-card"]').nth(i);
const message = () => tid('page-message');

async function sessionWorkflowName() {
  const r = await fetch(`${API}/api/kyc/sessions`, { method: 'POST' });
  assert.equal(r.status, 201);
  return (await r.json()).session.workflowName;
}

let defaultName = '';
let failed = false;
try {
  const [user, password] = adminCredentials();
  await step('Administrator signs in and the workflow page shows the default workflow', async () => {
    await page.goto(`${BASE}/admin/login`);
    await page.fill('#userName', user);
    await page.fill('#password', password);
    await page.click('button[type="submit"]');
    await page.locator('h1', { hasText: 'Dashboard' }).waitFor();
    await page.goto(`${BASE}/admin/workflows`);
    await tid('default-badge').waitFor();
    assert.equal(await tid('default-badge').count(), 1);
    defaultName = (await page.locator('[data-testid="definition-row"]', { has: tid('default-badge') }).locator('strong').innerText()).trim();
    assert.ok(defaultName.length > 0);
    assert.match(await page.locator('.fixed-note').innerText(), /cannot be added, removed, renamed or reordered/);
    assert.equal(await page.locator('app-metro-navigator .node').count(), 6);
  });

  await step('Create a new workflow: empty draft, not the default', async () => {
    await tid('new-workflow').click();
    await tid('wf-code').fill(code);
    await tid('wf-name').fill(`E2E journey ${code}`);
    await tid('wf-submit').click();
    await tid('requirements-empty').waitFor();
    await page.locator('[data-testid="page-message"]', { hasText: 'not the default' }).waitFor();
    assert.equal(await tid('default-badge').count(), 1);
    assert.match(await tid('mode-note').innerText(), /Uses document requirements/);
    assert.match(await tid('stage-notice').innerText(), /not active yet/);
  });

  await step('Validation reports the empty draft as invalid and publishing is refused', async () => {
    await tid('validate').click();
    await tid('validation-errors').waitFor();
    assert.match(await tid('validation-errors').innerText(), /At least one document requirement is needed/);
    assert.equal(await tid('publish').isDisabled(), true);
  });

  await step('Configure Aadhaar OR passport, plus PAN (alternative group, sides, quality settings)', async () => {
    for (let i = 0; i < 3; i++) {
      await tid('add-requirement').click();
      await card(i).waitFor(); // rendering is asynchronous (zoneless)
    }
    assert.equal(await page.locator('[data-testid="req-card"]').count(), 3);
    // 1: Aadhaar (default type), alternative group PROOF, tighter OCR confidence
    await card(0).locator('[data-testid="req-group"]').fill('proof');
    await card(0).locator('[data-testid="req-min-ocr"]').fill('0.85');
    // 2: passport, same group
    await card(1).locator('[data-testid="req-type"]').selectOption('PASSPORT');
    await card(1).locator('[data-testid="req-key"]').fill('PASSPORT_ID');
    await card(1).locator('[data-testid="req-name"]').fill('Indian passport');
    await card(1).locator('[data-testid="req-group"]').fill('proof');
    assert.equal(await card(1).locator('[data-testid="side-row"]').count(), 2); // photo page and address page
    // 3: PAN: front only by default; add an optional back side, then switch recapture off
    await card(2).locator('[data-testid="req-type"]').selectOption('PAN');
    await card(2).locator('[data-testid="req-key"]').fill('PAN_ID');
    await card(2).locator('[data-testid="req-name"]').fill('PAN card');
    assert.equal(await card(2).locator('[data-testid="side-row"]').count(), 1);
    await card(2).locator('[data-testid="add-side"]').click();
    await card(2).locator('[data-testid="side-row"]').nth(1).waitFor();
    await card(2).locator('[data-testid="side-label"]').nth(1).fill('Back (optional)');
    await card(2).locator('[data-testid="req-recapture"]').uncheck();
    await card(2).locator('[data-testid="req-attempts"]:disabled').waitFor();
    assert.match(await tid('group-summary').innerText(), /Aadhaar OR Indian passport/);
    assert.match(await tid('group-summary').innerText(), /satisfies the group/);
    // ordering: move PAN above the passport, then back (position is the configured order)
    await card(2).locator('[data-testid="req-up"]').click();
    await card(1).locator('strong', { hasText: 'PAN card' }).first().waitFor();
    await card(1).locator('[data-testid="req-down"]').click();
    await card(2).locator('strong', { hasText: 'PAN card' }).first().waitFor();
    await page.screenshot({ path: join(artifacts, 'wf-01-requirements.png'), fullPage: true });
  });

  await step('Unsaved requirement edits block publishing; saving keeps them and clears the validation result', async () => {
    await tid('publish').click();
    await page.locator('[data-testid="page-message"]', { hasText: 'Save or reset your document requirement changes' }).waitFor();
    await tid('save-requirements').click();
    await page.locator('.alert-success', { hasText: 'Document requirements saved' }).waitFor();
    assert.equal(await tid('validation-report').count(), 0);
    assert.equal(await page.locator('[data-testid="req-card"]').count(), 3);
    assert.equal(await card(0).locator('[data-testid="req-min-ocr"]').inputValue(), '0.85');
  });

  await step('Server-side validation passes; publish creates an immutable version that is NOT the default', async () => {
    await tid('validate').click();
    await page.locator('[data-testid="validation-report"]', { hasText: 'Validation passed' }).waitFor();
    await tid('publish').click();
    await page.locator('.alert-success', { hasText: 'published' }).waitFor();
    await page.locator('[data-testid="page-message"]', { hasText: 'not used by new sessions until you set' }).waitFor();
    await tid('not-default-badge').waitFor();
    assert.equal(await tid('publish').count(), 0);
    assert.equal(await tid('save-requirements').count(), 0);
    assert.equal(await card(0).locator('[data-testid="req-name"]').isDisabled(), true);
    assert.equal(await tid('default-badge').count(), 1);
    assert.equal(await page.locator('[data-testid="definition-row"]', { has: tid('default-badge') }).locator('strong').innerText(), defaultName);
    await page.screenshot({ path: join(artifacts, 'wf-02-published.png'), fullPage: true });
  });

  await step('Applicant behaviour is unchanged: new sessions still use the default workflow', async () => {
    assert.equal(await sessionWorkflowName(), defaultName);
  });

  await step('Set-as-default is a separate, confirmed action (cancelled here: the default is not changed)', async () => {
    const row = page.locator('[data-testid="definition-row"]', { hasText: code });
    await row.locator('[data-testid="set-default"]').click();
    assert.match(await tid('confirmation').innerText(), /does not publish anything/);
    await tid('confirm-cancel').click();
    await tid('confirmation').waitFor({ state: 'detached' });
    assert.equal(await sessionWorkflowName(), defaultName);
  });

  await step('Clone as new draft, then discard it after confirmation', async () => {
    await tid('clone-draft').click();
    await page.locator('.alert-success', { hasText: 'cloned from v1' }).waitFor();
    assert.equal(await page.locator('[data-testid="req-card"]').count(), 3);
    await tid('discard').click();
    assert.match(await tid('confirmation').innerText(), /Discard draft v2/);
    await tid('confirm-ok').click();
    await page.locator('.alert-success', { hasText: 'Draft discarded' }).waitFor();
  });

  await step('Retire asks for confirmation, then the version is retired and read-only', async () => {
    await page.locator('[data-testid="version-row"]', { hasText: 'v1' }).click();
    await tid('retire').click();
    assert.match(await tid('confirmation').innerText(), /Retire .* v1\?/);
    await tid('confirm-ok').click();
    await page.locator('.alert-success', { hasText: 'retired' }).waitFor();
    assert.equal(await tid('retire').count(), 0);
    assert.equal(await tid('publish').count(), 0);
    assert.equal(await sessionWorkflowName(), defaultName);
  });
} catch {
  failed = true;
}

await browser.close();
console.log(`\n${results.filter((r) => r.ok).length}/${results.length} steps passed`);
process.exit(failed ? 1 : 0);
