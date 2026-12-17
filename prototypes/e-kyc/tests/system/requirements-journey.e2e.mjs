// Start the stack with Liveness__Enabled=false and FaceMatch__Enabled=false (both on by default): this script uses the
// plain selfie and expects a clean run to pass automatically.
// Browser test for the Phase 5 stage 4 applicant requirement journey (real UI, real API, Chrome fake camera).
//   cd tests/system && node requirements-journey.e2e.mjs        (the stack must be running in its default configuration)
// It creates one throw-away workflow E2E4_<timestamp> (Aadhaar-or-passport, then PAN), publishes it and makes it the default
// for new sessions ONLY while it runs; the original default workflow is restored in a finally block. It drives its own
// sessions (found by their own session id, never by queue position), never decides or clears a review record, and never
// touches existing sessions or evidence. Leftover: a retired-able E2E4_* workflow definition and its synthetic sessions.
import { chromium } from 'playwright-core';
import { EXTRA_CARD_LINES, autoCaptured, waitStatus, watchUploads, stableCamera } from './auto-capture.mjs';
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
async function waitForCamera(page) {
  // The browser's fake camera sometimes refuses at start-up (environmental); "Try again" is what an applicant would press.
  for (let attempt = 0; ; attempt++) {
    if (await page.locator('[data-testid="auto-capture"]').waitFor({ state: 'visible', timeout: 20000 }).then(() => true, () => false)) return;
    assert.ok(attempt < 3 && (await page.locator('.veil-error').count()), 'the camera screen did not open');
    console.log('    ! the camera refused at start-up; "Try again"');
    await page.locator('.veil-error button', { hasText: 'Try again' }).click();
  }
}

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
  console.log(`E-KYC requirements journey test against ${BASE} (${channel})`);
  const [user, password] = adminCredentials();

  await step('Admin publishes a requirements workflow (Aadhaar-or-passport, then PAN) and makes it the default', async () => {
    const login = await api('POST', '/api/auth/login', { userName: user, password });
    assert.equal(login.status, 200);
    bearer = login.json.accessToken;
    const defs = (await api('GET', '/api/workflows/definitions')).json;
    originalDefaultId = defs.find((d) => d.isDefault)?.id ?? defs.find((d) => d.code === 'STANDARD_KYC').id;
    const code = `E2E4_${Date.now()}`;
    const draft = (await api('POST', '/api/workflows', { code, name: `Stage 4 browser test ${code}`, description: 'throw-away' })).json;
    const sides = (...keys) => keys.map((k, i) => ({ sideKey: k, label: { FRONT: 'Front', BACK: 'Back', ADDRESS_PAGE: 'Address page' }[k] ?? 'Photo page', sequence: i + 1, isRequired: true }));
    const req = (key, name, documentType, displayOrder, group, keys) => ({
      key, name, documentType, isRequired: true, displayOrder, instructions: `Show your ${name}.`, alternativeGroup: group,
      recaptureAllowed: true, maxAttempts: 2, sides: sides(...keys),
    });
    const set = await api('PUT', `/api/workflows/${draft.id}/requirements`, { requirements: [
      req('AADHAAR_ID', 'Aadhaar card', 'AADHAAR', 1, 'PROOF', ['FRONT', 'BACK']),
      req('PASSPORT_ID', 'Passport', 'PASSPORT', 2, 'PROOF', ['INFO_PAGE', 'ADDRESS_PAGE']),
      req('PAN_ID', 'PAN card', 'PAN', 3, null, ['FRONT']),
    ] });
    assert.equal(set.status, 200, JSON.stringify(set.json));
    const pub = await api('POST', `/api/workflows/${draft.id}/publish`, { notes: 'browser test' });
    assert.equal(pub.status, 200, JSON.stringify(pub.json));
    const def = await api('POST', `/api/workflows/definitions/${pub.json.workflowDefinitionId}/default`);
    assert.equal(def.status, 200, JSON.stringify(def.json));
  });

  // journey A: Aadhaar, attempts, bypass attempts, refresh, PAN, selfie
  const a = await newPage();
  let sessionA;
  await step('New requirements session shows the server checklist and starts at Aadhaar front', async () => {
    await a.goto(BASE);
    await a.click('[data-testid="start-capture"]');
    await waitForCamera(a);
    await a.locator('[data-testid="requirement-checklist"]').waitFor();
    assert.equal(await a.locator('[data-testid^="req-"][data-state]').count(), 3);
    assert.match(await text(a, 'requirement-next'), /Aadhaar card.*Front/s);
    assert.match(await a.locator('.headline').innerText(), /FRONT of Aadhaar card/i);
    sessionA = await sessionOf(a);
    await a.screenshot({ path: join(artifacts, 'req-01-start.png'), fullPage: true });
  });

  await step('Aadhaar front is captured; the server asks for the back', async () => {
    await useCard(a, 'AADHAAR_FRONT');
    await autoCapture(a, 'aadhaar-front');
    await waitText(a, 'requirement-next', /Aadhaar card.*Back/s);
    await waitText(a, 'attempts-AADHAAR_ID-FRONT', /1 of 2 attempts left/);
    assert.equal(await a.getAttribute('[data-testid="station-DOCUMENT_CAPTURE"]', 'data-status'), 'ACTIVE');
    // Stage 4.1: merely starting Aadhaar does not close the passport alternative.
    await waitText(a, 'req-state-PASSPORT_ID', /to do/);
    await a.locator('[data-testid="choose-PASSPORT_ID-INFO_PAGE"]').waitFor();
  });

  await step('Explicit recapture of the front uses the last attempt; the checklist then reports it exhausted', async () => {
    await a.click('[data-testid="choose-AADHAAR_ID-FRONT"]');
    await waitHeadline(a, /FRONT of Aadhaar card/);
    await autoCapture(a, 'aadhaar-front-retake');
    await waitText(a, 'attempts-AADHAAR_ID-FRONT', /0 of 2 attempts left/);
    await a.locator('[data-testid="exhausted-AADHAAR_ID-FRONT"]').waitFor();
    await waitText(a, 'requirement-next', /Aadhaar card.*Back/s);
  });

  await step('Direct API calls cannot bypass the server rules (order, attempts, legacy endpoint, token)', async () => {
    const { id, token } = sessionA;
    const pan = await directCapture(id, token, 'PAN_ID', 'FRONT', 0);
    assert.deepEqual([pan.status, pan.code], [409, 'REQUIREMENT_OUT_OF_ORDER']);
    const exhausted = await directCapture(id, token, 'AADHAAR_ID', 'FRONT', 2);
    assert.deepEqual([exhausted.status, exhausted.code], [409, 'ATTEMPTS_EXHAUSTED']);
    const stale = await directCapture(id, token, 'AADHAAR_ID', 'BACK', 5);
    assert.deepEqual([stale.status, stale.code], [409, 'STALE_CAPTURE']);
    const unknown = await directCapture(id, token, 'DL_ID', 'FRONT', 0);
    assert.deepEqual([unknown.status, unknown.code], [409, 'REQUIREMENT_NOT_IN_WORKFLOW']);
    assert.equal((await directCapture(id, 'not-the-token', 'AADHAAR_ID', 'BACK', 0)).status, 403);
    // The legacy endpoint is closed for documents on a requirements session.
    const form = new FormData();
    form.append('captureType', 'DOCUMENT_FRONT');
    form.append('file', new Blob([readFileSync(join(cardsDir, 'PAN_FRONT.jpg'))], { type: 'image/jpeg' }), 'x.jpg');
    const legacy = await fetch(`${API}/api/kyc/sessions/${id}/capture`, { method: 'POST', headers: { 'X-KYC-Session-Token': token }, body: form });
    assert.equal(legacy.status, 409);
    assert.equal((await legacy.json()).code, 'REQUIREMENT_CAPTURE_REQUIRED');
  });

  await step('Refresh resumes from the server: progress and attempt counts are kept', async () => {
    await a.reload();
    await a.locator('[data-testid="requirement-checklist"]').waitFor();
    await waitText(a, 'attempts-AADHAAR_ID-FRONT', /0 of 2 attempts left/);
    await waitText(a, 'requirement-next', /Aadhaar card.*Back/s);
    await waitForCamera(a);
  });

  await step('Aadhaar back completes Aadhaar; the passport alternative is not needed; PAN comes next automatically', async () => {
    await useCard(a, 'AADHAAR_BACK');
    await autoCapture(a, 'aadhaar-back');
    await waitText(a, 'requirement-next', /PAN card.*Front/s);
    await waitText(a, 'req-state-AADHAAR_ID', /done/);
    await waitText(a, 'req-state-PASSPORT_ID', /not needed/);
    assert.equal(await a.locator('[data-testid="choose-PASSPORT_ID-INFO_PAGE"]').count(), 0);
    const blocked = await directCapture(sessionA.id, sessionA.token, 'PASSPORT_ID', 'INFO_PAGE', 0);
    assert.deepEqual([blocked.status, blocked.code], [409, 'ALTERNATIVE_ALREADY_CHOSEN']);
    await a.screenshot({ path: join(artifacts, 'req-02-pan-next.png'), fullPage: true });
  });

  await step('PAN capture finishes the documents; the journey continues to the selfie and the final result', async () => {
    await useCard(a, 'PAN_FRONT');
    await autoCapture(a, 'pan');
    await a.waitForFunction(() => document.querySelector('[data-testid="station-SELFIE_CAPTURE"]')?.getAttribute('data-status') === 'ACTIVE', null, { timeout: 120000 });
    await waitText(a, 'requirement-percent', /100%/);
    await useCard(a, 'FACE');
    await autoCapture(a, 'selfie');
    await a.locator('[data-testid="result-panel"]').waitFor({ timeout: 30000 });
    assert.match(await text(a, 'result-panel'), /DEMO RESULT/);
    await a.screenshot({ path: join(artifacts, 'req-03-result.png'), fullPage: true });
  });

  await step('Audit events for requirement progress, captures, rejections, recapture and alternatives exist (read by session id)', async () => {
    const res = await api('GET', `/api/kyc/sessions/${sessionA.id}/events`);
    assert.equal(res.status, 200);
    const events = res.json ?? [];
    const types = new Set(events.map((e) => e.eventType));
    for (const t of ['REQUIREMENT_PROGRESS_INITIALIZED', 'REQUIREMENT_SIDE_CAPTURED', 'REQUIREMENT_RECAPTURE_REQUESTED', 'REQUIREMENT_ATTEMPTS_EXHAUSTED', 'REQUIREMENT_COMPLETED', 'REQUIREMENT_ALTERNATIVE_SATISFIED', 'REQUIREMENT_CAPTURE_REJECTED']) {
      assert.ok(types.has(t), `audit event ${t} missing`);
    }
  });

  // journey B: the other alternative (passport)
  const b = await newPage();
  let sessionB;
  await step('Alternative group: choosing the passport makes the Aadhaar requirement disappear as an option', async () => {
    await b.goto(BASE);
    await b.click('[data-testid="start-capture"]');
    await waitForCamera(b);
    sessionB = await sessionOf(b);
    await b.locator('[data-testid="alternative-note"]').first().waitFor();
    await b.click('[data-testid="choose-PASSPORT_ID-INFO_PAGE"]');
    await waitHeadline(b, /PHOTO PAGE of Passport/);
    await useCard(b, 'PASSPORT_FRONT');
    await autoCapture(b, 'passport');
    // Both passport pages are mandatory: the address page comes next.
    await waitText(b, 'requirement-next', /Passport.*Address page/s);
    await useCard(b, 'PASSPORT_BACK');
    await autoCapture(b, 'passport-address');
    await waitText(b, 'req-state-PASSPORT_ID', /done/);
    await waitText(b, 'req-state-AADHAAR_ID', /not needed/);
    await waitText(b, 'requirement-next', /PAN card.*Front/s);
    const blocked = await directCapture(sessionB.id, sessionB.token, 'AADHAAR_ID', 'FRONT', 0);
    assert.deepEqual([blocked.status, blocked.code], [409, 'ALTERNATIVE_ALREADY_CHOSEN']);
  });

  await step('Second tab / replay: a stale duplicate of the passport capture is rejected and changes nothing', async () => {
    const stale = await directCapture(sessionB.id, sessionB.token, 'PASSPORT_ID', 'INFO_PAGE', 0);
    assert.equal(stale.status, 409);
    assert.ok(['STALE_CAPTURE', 'ALTERNATIVE_ALREADY_CHOSEN', 'ATTEMPTS_EXHAUSTED', 'RECAPTURE_NOT_ALLOWED'].includes(stale.code), stale.code);
    await waitText(b, 'attempts-PASSPORT_ID-INFO_PAGE', /1 of 2 attempts left/);
  });

  await step('PAN and selfie complete the second requirements session', async () => {
    await useCard(b, 'PAN_FRONT');
    await autoCapture(b, 'b-pan');
    await b.waitForFunction(() => document.querySelector('[data-testid="station-SELFIE_CAPTURE"]')?.getAttribute('data-status') === 'ACTIVE', null, { timeout: 120000 });
    await useCard(b, 'FACE');
    await autoCapture(b, 'b-selfie');
    await b.locator('[data-testid="result-panel"]').waitFor({ timeout: 30000 });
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
  await Promise.race([browser.close(), new Promise((r) => setTimeout(r, 15000))]);  // teardown only: a stuck Chrome close must not hang the run
  const ok = results.filter((r) => r.ok).length;
  console.log(`\n${ok}/${results.length} steps passed${recoveries.length ? `, ${recoveries.length} camera recoveries (${recoveries.join(', ')})` : ', 0 camera recoveries'}`);
  process.exit(exitCode);
}
