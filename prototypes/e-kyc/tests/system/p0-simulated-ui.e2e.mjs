// P0 containment, reviewer UI: simulated check results are shown as SIMULATED and never as passed.
// DISPOSABLE STACK ONLY (tests/p0-e2e): web 4310, API 5190. Needs at least one finished synthetic session that ran the mock
// checks (tests/integration/test_p0_containment_live.py creates some).
//   cd tests/system && node p0-simulated-ui.e2e.mjs      (EKYC_UI_URL, EKYC_API_URL, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD set)
import { chromium } from 'playwright-core';
import { existsSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const BASE = process.env.EKYC_UI_URL;
const API = process.env.EKYC_API_URL;
assert.ok(BASE?.endsWith(':4310') && API?.endsWith(':5190'), 'run this against the disposable P0 stack only (tests/p0-e2e)');
const [user, password] = [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
assert.ok(user && password, 'set EKYC_ADMIN_USER and EKYC_ADMIN_PASSWORD');
const artifacts = join(here, 'artifacts');
mkdirSync(artifacts, { recursive: true });

const login = await fetch(`${API}/api/auth/login`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ userName: user, password }) });
assert.equal(login.status, 200);
const auth = { authorization: `Bearer ${(await login.json()).accessToken}` };

// Find synthetic sessions that carry simulated (mock) checks, through the API.
const list = await (await fetch(`${API}/api/admin/sessions?pageSize=100`, { headers: auth })).json();
const rows = Array.isArray(list) ? list : list.items;
let target = null;
for (const s of rows) {
  const detail = await (await fetch(`${API}/api/admin/sessions/${s.id}`, { headers: auth })).json();
  if (detail.allChecks.some((c) => c.isMock)) { target = { id: s.id, detail }; break; }
}
assert.ok(target, 'no session with simulated checks found; run the live API tests first');
const mocks = target.detail.allChecks.filter((c) => c.isMock);
assert.ok(mocks.every((c) => c.status === 'SIMULATED'), `API reports: ${mocks.map((c) => `${c.checkType}=${c.status}`).join(', ')}`);

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({ channel, headless: !process.env.HEADED });
let code = 0;
try {
  const page = await (await browser.newContext({ viewport: { width: 1440, height: 1400 } })).newPage();
  await page.goto(`${BASE}/admin/login`);
  await page.fill('#userName', user);
  await page.fill('#password', password);
  await page.click('button[type="submit"]');
  await page.locator('h1', { hasText: 'Dashboard' }).waitFor();
  await page.goto(`${BASE}/admin/sessions/${target.id}`);
  const rowsLocator = page.locator('tr', { has: page.locator('.mock') });
  await rowsLocator.first().waitFor({ timeout: 30000 });
  const n = await rowsLocator.count();
  assert.ok(n >= 1);
  for (let i = 0; i < n; i++) {
    const text = (await rowsLocator.nth(i).innerText()).toUpperCase();
    assert.ok(text.includes('SIMULATED'), `row ${i} should say SIMULATED: ${text}`);
    assert.ok(!/\bPASSED\b/.test(text), `row ${i} must not say PASSED: ${text}`);
    const tone = await rowsLocator.nth(i).locator('app-status-badge .badge').getAttribute('data-tone');
    assert.notEqual(tone, 'success', `row ${i} must not use the success tone`);
  }
  await page.screenshot({ path: join(artifacts, 'p0-simulated-checks.png'), fullPage: true });
  console.log(`  ✔ ${n} simulated check row(s) of session ${target.id.slice(0, 8)} show SIMULATED, none shows PASSED or the success tone`);
} catch (e) {
  console.log(`  ✘ ${e.message.split('\n').slice(0, 8).join('\n    ')}`);
  code = 1;
} finally {
  await browser.close();
  process.exit(code);
}
