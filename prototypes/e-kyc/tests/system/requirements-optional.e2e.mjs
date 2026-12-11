// Start the stack with Liveness__Enabled=false and FaceMatch__Enabled=false (both on by default): this script uses the
// plain selfie and expects a clean run to pass automatically.
// Browser test for Phase 5 stage 4.1 optional requirements and skip (real UI, real API, Chrome fake camera).
//   cd tests/system && node requirements-optional.e2e.mjs        (the stack must be running in its default configuration)
// It creates one throw-away workflow E2E41_<timestamp> (PAN mandatory, passport optional), publishes it and makes it the default
// for new sessions ONLY while it runs; the original default workflow is restored in a finally block. It drives its own
// sessions (found by their own session id, never by queue position), never decides or clears a review record, and never
// touches existing sessions or evidence. Leftover: a retired-able E2E41_* workflow definition and its synthetic sessions.
import { chromium } from 'playwright-core';
import { EXTRA_CARD_LINES, autoCaptured, waitStatus, watchUploads, stableCamera, describeScreens } from './auto-capture.mjs';
import { spawnSync } from 'node:child_process';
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

// synthetic cards (same generator as kyc-journey.e2e.mjs)
const cardsDir = join(artifacts, 'cards');
function generateCards() {
  const python = join(root, 'ai-engine', '.venv', 'Scripts', 'python.exe');
  const code = [
    'import sys; from pathlib import Path; from tests.fixtures.synthetic_cards import card_bytes',
    'out = Path(sys.argv[1]); out.mkdir(parents=True, exist_ok=True)',
    'for t in ("AADHAAR", "PAN", "PASSPORT"):',
    '    for s in ("FRONT", "BACK"):',
    '        (out / f"{t}_{s}.jpg").write_bytes(card_bytes(t, "FRONT" if t == "PAN" else s))',
    ...EXTRA_CARD_LINES,
  ].join('\n');
  const r = spawnSync(python, ['-c', code, cardsDir], { cwd: join(root, 'ai-engine'), encoding: 'utf8' });
  if (r.status !== 0) throw new Error(`card generation failed: ${r.stderr}`);
}
generateCards();
const cardDataUrl = (name) => `data:image/jpeg;base64,${readFileSync(join(cardsDir, `${name}.jpg`)).toString('base64')}`;
async function useCard(page, name) {
  await page.evaluate(async (url) => {
    if (!url) { window.__ekycFakeFrame = null; return; }
    const img = new Image();
    img.src = url;
    await img.decode();
    window.__ekycFakeFrame = img;
  }, name ? cardDataUrl(name) : null);
}

// tiny API client
let bearer = null;
async function api(method, path, body, headers = {}) {
  const res = await fetch(`${API}${path}`, {
    method,
    headers: { ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}), ...(body ? { 'Content-Type': 'application/json' } : {}), ...headers },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: res.status, json };
}

/** Multipart capture straight against the API, bypassing the UI (to prove the server, not Angular, enforces the rules). */
async function directCapture(sessionId, token, req, side, expectedAttempt, jpeg = readFileSync(join(cardsDir, 'PAN_FRONT.jpg'))) {
  const form = new FormData();
  if (expectedAttempt !== null) form.append('expectedAttempt', String(expectedAttempt));
  form.append('file', new Blob([jpeg], { type: 'image/jpeg' }), 'x.jpg');
  const res = await fetch(`${API}/api/kyc/sessions/${sessionId}/requirements/${req}/sides/${side}/capture`, {
    method: 'POST', headers: token ? { 'X-KYC-Session-Token': token } : {}, body: form,
  });
  let json = null;
  try { json = await res.json(); } catch { /* empty */ }
  return { status: res.status, code: json?.code };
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
    await describeScreens(browser);
    throw e;
  }
}

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({
  channel, headless: process.env.HEADED ? false : true,
  args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'],
});

async function newPage() {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1100 }, permissions: ['camera'] });
  await stableCamera(context, channel);
  await context.addInitScript(() => {
    const draw = CanvasRenderingContext2D.prototype.drawImage;
    CanvasRenderingContext2D.prototype.drawImage = function (...args) {
      draw.apply(this, args);
      const card = window.__ekycFakeFrame;
      if (card && args[0] instanceof HTMLVideoElement) {
        const { width: w, height: h } = this.canvas;
        const k = Math.min(w / card.naturalWidth, h / card.naturalHeight);
        this.fillStyle = '#6b6259';
        this.fillRect(0, 0, w, h);
        draw.call(this, card, (w - card.naturalWidth * k) / 2, (h - card.naturalHeight * k) / 2, card.naturalWidth * k, card.naturalHeight * k);
      }
    };
    // Chrome's fake device occasionally ends its own track; record it so a recovery can be reported (same as kyc-journey.e2e.mjs).
    window.__camlog = [];
    const gum = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia = async (c) => {
      const stream = await gum(c);
      stream.getVideoTracks()[0]?.addEventListener('ended', () => window.__camlog.push('track ENDED by browser'));
      return stream;
    };
  });
  const page = await context.newPage();
  watchUploads(page);
  page.on('pageerror', (e) => console.log('    [page error]', e.message));
  return page;
}

const recoveries = [];
/** Chrome's fake capture device occasionally ends its own track; only that is recovered from, through "Try again". */
async function recoverCamera(page, label, attempt) {
  const veil = page.locator('.veil-error');
  const log = await page.evaluate(() => window.__camlog ?? null);
  const text = (await veil.innerText()).replace(/\s+/g, ' ');
  const glitch = log ? log.some((l) => l.startsWith('track ENDED by browser')) : /disconnected|stopped/i.test(text);
  if (!glitch || attempt > 3) throw new Error(`camera error veil: ${text}`);
  recoveries.push(label);
  console.log(`    ! ${label}: the browser ended the camera track; "Try again" #${attempt}`);
  await page.waitForTimeout(1500);
  await veil.locator('button', { hasText: 'Try again' }).click();
}

/** Capture is automatic: wait until the camera screen is looking. */
const waitForCamera = (page) => page.locator('[data-testid="auto-capture"]').waitFor({ state: 'visible', timeout: 30000 });

const autoCapture = (page, label) => autoCaptured(page, label, { onCameraError: recoverCamera });

const text = (page, id) => page.locator(`[data-testid="${id}"]`).innerText();
const waitText = async (page, id, re, timeout = 15000) => {
  await page.waitForFunction(([i, src]) => new RegExp(src, 'i').test(document.querySelector(`[data-testid="${i}"]`)?.textContent ?? ''), [id, re.source], { timeout });
};
const waitHeadline = (page, re) => page.waitForFunction((src) => new RegExp(src, 'i').test(document.querySelector('.headline')?.textContent ?? ''), re.source, { timeout: 15000 });
const sessionOf = (page) => page.evaluate(() => JSON.parse(sessionStorage.getItem('ekyc.session')));

let originalDefaultId = null;
let exitCode = 0;
try {
  console.log(`E-KYC optional-requirements test against ${BASE} (${channel})`);
  const [user, password] = adminCredentials();

  await step('Admin publishes a requirements workflow (PAN mandatory, passport optional) and makes it the default', async () => {
    const login = await api('POST', '/api/auth/login', { userName: user, password });
    assert.equal(login.status, 200);
    bearer = login.json.accessToken;
    const defs = (await api('GET', '/api/workflows/definitions')).json;
    originalDefaultId = defs.find((d) => d.isDefault)?.id ?? defs.find((d) => d.code === 'STANDARD_KYC').id;
    const code = `E2E41_${Date.now()}`;
    const draft = (await api('POST', '/api/workflows', { code, name: `Stage 4.1 browser test ${code}`, description: 'throw-away' })).json;
    const sides = (...keys) => keys.map((k, i) => ({ sideKey: k, label: { FRONT: 'Front', BACK: 'Back', ADDRESS_PAGE: 'Address page' }[k] ?? 'Photo page', sequence: i + 1, isRequired: true }));
    const req = (key, name, documentType, displayOrder, isRequired, keys) => ({
      key, name, documentType, isRequired, displayOrder, instructions: `Show your ${name}.`, alternativeGroup: null,
      recaptureAllowed: true, maxAttempts: 2, sides: sides(...keys),
    });
    const set = await api('PUT', `/api/workflows/${draft.id}/requirements`, { requirements: [
      req('PAN_ID', 'PAN card', 'PAN', 1, true, ['FRONT']),
      req('PASSPORT_ID', 'Passport', 'PASSPORT', 2, false, ['INFO_PAGE', 'ADDRESS_PAGE']),
    ] });
    assert.equal(set.status, 200, JSON.stringify(set.json));
    const pub = await api('POST', `/api/workflows/${draft.id}/publish`, { notes: 'browser test' });
    assert.equal(pub.status, 200, JSON.stringify(pub.json));
    const def = await api('POST', `/api/workflows/definitions/${pub.json.workflowDefinitionId}/default`);
    assert.equal(def.status, 200, JSON.stringify(def.json));
  });

  async function directSkip(sessionId, token, req) {
    const res = await fetch(`${API}/api/kyc/sessions/${sessionId}/requirements/${req}/skip`, { method: 'POST', headers: token ? { 'X-KYC-Session-Token': token } : {} });
    let json = null;
    try { json = await res.json(); } catch { /* empty */ }
    return { status: res.status, code: json?.code, json };
  }

  // journey C: mandatory done, optional stays open, explicit skip
  const c = await newPage();
  let sessionC;
  await step('Mandatory PAN completes but the optional passport stays available with a skip control (station not closed)', async () => {
    await c.goto(BASE);
    await c.click('[data-testid="start-capture"]');
    await waitForCamera(c);
    sessionC = await sessionOf(c);
    assert.equal(await c.locator('[data-testid="skip-PAN_ID"]').count(), 0, 'a mandatory requirement has no skip control');
    assert.equal((await directSkip(sessionC.id, sessionC.token, 'PAN_ID')).code, 'MANDATORY_CANNOT_BE_SKIPPED');
    await useCard(c, 'PAN_FRONT');
    await autoCapture(c, 'c-pan');
    await waitText(c, 'req-state-PAN_ID', /done/);
    await waitText(c, 'requirement-next', /Passport.*optional/s);
    await c.locator('[data-testid="skip-PASSPORT_ID"]').waitFor();
    assert.equal(await c.getAttribute('[data-testid="station-DOCUMENT_CAPTURE"]', 'data-status'), 'ACTIVE');
    assert.doesNotMatch(await text(c, 'req-state-PASSPORT_ID'), /done/i);
    await c.screenshot({ path: join(artifacts, 'opt-01-optional-open.png'), fullPage: true });
  });

  await step('Skip asks for confirmation; cancelling changes nothing; refresh keeps the optional open', async () => {
    await c.click('[data-testid="skip-PASSPORT_ID"]');
    await c.locator('[data-testid="skip-confirm-PASSPORT_ID"]').waitFor();
    await c.click('[data-testid="skip-no-PASSPORT_ID"]');
    await c.locator('[data-testid="skip-confirm-PASSPORT_ID"]').waitFor({ state: 'detached', timeout: 10000 });
    assert.equal(await c.locator('[data-testid="skip-confirm-PASSPORT_ID"]').count(), 0);
    assert.match(await text(c, 'req-state-PASSPORT_ID'), /to do/i);
    await c.reload();
    await c.locator('[data-testid="requirement-checklist"]').waitFor();
    await waitText(c, 'requirement-next', /Passport.*optional/s);
    await waitForCamera(c);
  });

  await step('Confirmed skip is server-authoritative, shown as Skipped (not Done), and the journey continues to the selfie', async () => {
    await c.click('[data-testid="skip-PASSPORT_ID"]');
    await c.click('[data-testid="skip-yes-PASSPORT_ID"]');
    await c.waitForFunction(() => document.querySelector('[data-testid="station-SELFIE_CAPTURE"]')?.getAttribute('data-status') === 'ACTIVE', null, { timeout: 120000 });
    await waitText(c, 'req-state-PASSPORT_ID', /skipped/);
    assert.doesNotMatch(await text(c, 'req-state-PASSPORT_ID'), /done/i);
    const o = await api('GET', `/api/kyc/sessions/${sessionC.id}/requirements`, null, { 'X-KYC-Session-Token': sessionC.token });
    assert.equal(o.json.requirements.find((r) => r.key === 'PASSPORT_ID').state, 'SKIPPED');
    // Duplicate and late requests are refused and change nothing.
    assert.equal((await directSkip(sessionC.id, sessionC.token, 'PASSPORT_ID')).status, 409);
    assert.equal((await directCapture(sessionC.id, sessionC.token, 'PASSPORT_ID', 'INFO_PAGE', 0)).status, 409);
    await c.screenshot({ path: join(artifacts, 'opt-02-skipped.png'), fullPage: true });
  });

  await step('Skip survives a refresh; the journey finishes; audit has the skip (keys only)', async () => {
    await c.reload();
    await c.locator('[data-testid="requirement-checklist"]').waitFor();
    await waitText(c, 'req-state-PASSPORT_ID', /skipped/);
    await waitForCamera(c);
    await useCard(c, 'FACE');
    await autoCapture(c, 'c-selfie');
    await c.locator('[data-testid="result-panel"]').waitFor({ timeout: 30000 });
    const events = (await api('GET', `/api/kyc/sessions/${sessionC.id}/events`)).json ?? [];
    const types = events.map((e) => e.eventType);
    assert.ok(types.includes('REQUIREMENT_SKIPPED'), 'REQUIREMENT_SKIPPED missing');
    assert.ok(types.includes('REQUIREMENT_SKIP_REJECTED'), 'REQUIREMENT_SKIP_REJECTED missing');
    const skipped = events.find((e) => e.eventType === 'REQUIREMENT_SKIPPED');
    assert.doesNotMatch(JSON.stringify(skipped), /storage|\.jpg|\.enc/i);
  });

  // journey D: the optional requirement is captured instead
  const dPage = await newPage();
  await step('Optional passport can be captured after the mandatory PAN, and then completes the station', async () => {
    await dPage.goto(BASE);
    await dPage.click('[data-testid="start-capture"]');
    await waitForCamera(dPage);
    await useCard(dPage, 'PAN_FRONT');
    await autoCapture(dPage, 'd-pan');
    await waitText(dPage, 'requirement-next', /Passport.*optional/s);
    await useCard(dPage, 'PASSPORT_FRONT');
    await autoCapture(dPage, 'd-passport');
    await waitText(dPage, 'requirement-next', /Passport.*Address page/s);
    await useCard(dPage, 'PASSPORT_BACK');
    await autoCapture(dPage, 'd-passport-address');
    await dPage.waitForFunction(() => document.querySelector('[data-testid="station-SELFIE_CAPTURE"]')?.getAttribute('data-status') === 'ACTIVE', null, { timeout: 120000 });
    await waitText(dPage, 'req-state-PASSPORT_ID', /done/);
    await useCard(dPage, 'FACE');
    await autoCapture(dPage, 'd-selfie');
    await dPage.locator('[data-testid="result-panel"]').waitFor({ timeout: 30000 });
  });
} catch (e) {
  exitCode = 1;
  console.error('\nFAILED:', e.message);
} finally {
  if (bearer && originalDefaultId) {
    const r = await api('POST', `/api/workflows/definitions/${originalDefaultId}/default`);
    console.log(`  ${r.status === 200 ? '✔' : '✘'} original default workflow restored (HTTP ${r.status})`);
    if (r.status !== 200) exitCode = 1;
  }
  await browser.close();
  const ok = results.filter((r) => r.ok).length;
  console.log(`\n${ok}/${results.length} steps passed${recoveries.length ? `, ${recoveries.length} camera recoveries (${recoveries.join(', ')})` : ', 0 camera recoveries'}`);
  process.exit(exitCode);
}
