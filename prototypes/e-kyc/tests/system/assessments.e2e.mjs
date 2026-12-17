// The reviewer's assessment view, in a real browser, against the Angular console and the .NET API.
// DISPOSABLE STACK ONLY (tests/p0-e2e): web 4310, API 5190. Needs the case left waiting for review by
// tests/integration/test_assessment_journey_live.py, whose id it reads from tests/p0-e2e/.state/assessment-case.txt.
//   cd tests/system && node assessments.e2e.mjs      (EKYC_UI_URL, EKYC_API_URL, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD set)
import { chromium } from 'playwright-core';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const BASE = process.env.EKYC_UI_URL;
const API = process.env.EKYC_API_URL;
assert.ok(BASE?.endsWith(':4310') && API?.endsWith(':5190'), 'run this against the disposable P0 stack only (tests/p0-e2e)');
const user = process.env.EKYC_ADMIN_USER;
const password = process.env.EKYC_ADMIN_PASSWORD;
assert.ok(user && password, 'set the administrator credentials');
const caseId = readFileSync(join(here, '..', 'p0-e2e', '.state', 'assessment-case.txt'), 'utf8').trim();
const artifacts = join(here, 'artifacts');
mkdirSync(artifacts, { recursive: true });

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({ channel, headless: !process.env.HEADED });
const step = (text) => console.log(`  ✔ ${text}`);
let code = 0;
try {
  const page = await (await browser.newContext({ viewport: { width: 1440, height: 1400 } })).newPage();
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(`${BASE}/admin/login`);
  await page.fill('#userName', user);
  await page.fill('#password', password);
  await page.click('button[type="submit"]');
  const id = (t) => page.locator(`[data-testid="${t}"]`);
  await id('nav-reviews').waitFor();

  await page.goto(`${BASE}/admin/sessions/${caseId}`);
  await id('assessments').waitFor();
  const text = await id('assessments').innerText();
  for (const heading of ['Pan id', 'Aadhaar id', 'Agreement between documents', 'Biometric checks', 'Compared values'])
    assert.ok(text.toLowerCase().includes(heading.toLowerCase()), `no section ${heading}`);
  step('each document, the comparison, the biometric checks and the compared values have their own section');

  assert.match(await id('assessment-unresolved').innerText(), /\d+ mandatory check\(s\) unresolved/);
  assert.equal(await id('assessments').locator('.summary.clear').count(), 0);
  assert.equal(await id('assessments').locator('.outcome[data-tone="good"]').count(), 0);
  step('mandatory checks are shown as unresolved and nothing is shown as passed');

  const outcomes = async (type) => id('assessments').locator(`tr[data-type="${type}"]`).evaluateAll((rows) => rows.map((r) => r.dataset.outcome));
  for (const [type, allowed] of [
    ['PRESENTATION_ATTACK', ['UNAVAILABLE', 'SIMULATED']], ['INJECTION_REPLAY', ['UNAVAILABLE', 'INCONCLUSIVE']],
    ['FACE_MATCH', ['UNAVAILABLE', 'INCONCLUSIVE']], ['ACTIVE_LIVENESS', ['INCONCLUSIVE', 'FAILED']],
  ]) {
    const seen = await outcomes(type);
    assert.ok(seen.length && seen.every((o) => allowed.includes(o)), `${type}: ${seen}`);
    step(`${type}: ${seen.join(', ')}`);
  }
  await id('review-blockers').waitFor();
  step('the decision panel shows why approval is blocked');

  await id('assessments-refresh').click();
  await page.waitForTimeout(1500);
  assert.equal(await id('assessments').locator('.outcome[data-tone="good"]').count(), 0);
  step('running the assessments again keeps the same picture');
  await page.screenshot({ path: join(artifacts, 'assessments.png'), fullPage: true });
  assert.deepEqual(errors, []);
  step('no errors in the page');
} catch (e) {
  console.log(`  ✘ ${e.message.split('\n').slice(0, 8).join('\n    ')}`);
  code = 1;
} finally {
  await browser.close();
  process.exit(code);
}
