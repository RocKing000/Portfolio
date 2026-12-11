// Failure and recovery paths in a real browser. ISOLATED STACK ONLY (tests/isolated-stack): this script stops and restarts
// the processing service, makes its own sessions' evidence files read-only and back-dates its own session in EKyc_OcrDemo.
// Start the stack with Liveness__Enabled=false and FaceMatch__Enabled=false, then:  cd tests/system && node failure-paths.e2e.mjs
// The camera is fake (pictures are drawn into the video frame) and "unplugging" is simulated by ending the track.
import { chromium } from 'playwright-core';
import { EXTRA_CARD_LINES, autoCaptured, waitStatus, watchUploads, stableCamera, describeScreens } from './auto-capture.mjs';
import { spawn, spawnSync } from 'node:child_process';
import { appendFileSync, chmodSync, existsSync, mkdirSync, readFileSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const state = join(root, 'tests', 'isolated-stack', '.state');
const BASE = process.env.EKYC_UI_URL;
const API = process.env.EKYC_API_URL;
assert.ok(BASE?.endsWith(':4300') && API?.endsWith(':5180'), 'run this against the isolated stack only (see its README)');
const [user, password] = [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
const artifacts = join(here, 'artifacts');
mkdirSync(artifacts, { recursive: true });

const python = join(root, 'ai-engine', '.venv', 'Scripts', 'python.exe');
const cardsDir = join(artifacts, 'cards');
const made = spawnSync(python, ['-c', [
  'import sys; from pathlib import Path; from tests.fixtures.synthetic_cards import card_bytes',
  'out = Path(sys.argv[1]); out.mkdir(parents=True, exist_ok=True)',
  'for s in ("FRONT", "BACK"):',
  '    (out / f"AADHAAR_{s}.jpg").write_bytes(card_bytes("AADHAAR", s))',
  ...EXTRA_CARD_LINES,
  // A sharp, well lit card that is no identity document: the check can only say it does not recognise it.
  'u = render_card("OTHER"); u.paste((238, 236, 228), (0, 0, u.width, u.height)); d = ImageDraw.Draw(u)',
  'for i, t in enumerate(["SPRINGFIELD PUBLIC LIBRARY", "READER MEMBERSHIP", "BORROW UP TO SIX BOOKS", "OPEN WEEKDAYS NINE TO FIVE"]):',
  '    d.text((60, 90 + i * 90), t, fill=(20, 20, 30), font=_font(40))',
  '_place(u).save(out / "UNREADABLE.jpg", "JPEG", quality=90)',
].join('\n'), cardsDir], { cwd: join(root, 'ai-engine'), encoding: 'utf8' });
assert.equal(made.status, 0, made.stderr);
const cardUrl = (name) => `data:image/jpeg;base64,${readFileSync(join(cardsDir, `${name}.jpg`)).toString('base64')}`;
const useCard = (page, name) => page.evaluate(async (url) => {
  const img = new Image();
  img.src = url;
  await img.decode();
  window.__ekycFakeFrame = img;
}, cardUrl(name));

let bearer = null;
async function api(method, path, body) {
  const res = await fetch(`${API}${path}`, {
    method,
    headers: { ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}), ...(body ? { 'Content-Type': 'application/json' } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  return { status: res.status, json: text ? JSON.parse(text) : null };
}

const results = [];
async function step(name, fn) {
  const t = Date.now();
  try {
    await fn();
    results.push(true);
    console.log(`  ✔ ${name} (${Math.round((Date.now() - t) / 1000)} s)`);
  } catch (e) {
    results.push(false);
    console.log(`  ✘ ${name}\n    ${e.message.split('\n').slice(0, 10).join('\n    ')}`);
    await describeScreens(browser);
    throw e;
  }
}

// the processing service of the isolated stack
const pids = join(state, 'pids.txt');
let processingPid = Number(readFileSync(pids, 'utf8').split(/\r?\n/)[0]); // stack.ps1 starts it first
const stopProcessing = () => spawnSync('taskkill.exe', ['/PID', String(processingPid), '/T', '/F']);
let processingDown = false;
async function startProcessing() {
  const child = spawn(python, ['main.py'], {
    cwd: join(root, 'ai-engine'), detached: true, stdio: 'ignore',
    env: { ...process.env, EKYC_AI_PORT: '8100', PYTHONUNBUFFERED: '1' },
  });
  child.unref();
  processingPid = child.pid;
  appendFileSync(pids, `${child.pid}\r\n`); // so that "stack.ps1 stop" ends it too
  for (let i = 0; i < 240; i++) {
    if (await fetch('http://127.0.0.1:8100/api/v1/ocr/readiness').then((r) => r.ok, () => false)) { processingDown = false; return; }
    await new Promise((r) => setTimeout(r, 1000));
  }
  throw new Error('the processing service did not come back');
}

// evidence files of one synthetic session
function evidenceFiles(sessionId) {
  const folder = sessionId.replaceAll('-', '').toLowerCase();
  const found = [];
  const walk = (dir) => {
    for (const e of readdirSync(dir, { withFileTypes: true })) {
      const path = join(dir, e.name);
      if (e.isDirectory()) walk(path);
      else if (path.toLowerCase().includes(folder)) found.push(path);
    }
  };
  walk(join(state, 'storage'));
  return found;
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
    // Switches the test flips: refuse permission, or behave as if the camera had been unplugged.
    const gum = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia = async (c) => {
      const blocked = sessionStorage.getItem('test.camera');
      if (blocked) throw new DOMException('test', blocked);
      const stream = await gum(c);
      window.__track = stream.getVideoTracks()[0];
      return stream;
    };
  });
  const page = await context.newPage();
  watchUploads(page);
  page.on('pageerror', (e) => console.log('    [page error]', e.message));
  return page;
}

const sessionOf = (page) => page.evaluate(() => JSON.parse(sessionStorage.getItem('ekyc.session')));
const waitForCamera = (page) => page.locator('[data-testid="auto-capture"]').waitFor({ state: 'visible', timeout: 60000 });
const errorVeil = (page, pattern) => page.locator('.veil-error', { hasText: pattern }).waitFor({ timeout: 30000 });

let exitCode = 0;
try {
  console.log(`E-KYC failure paths against ${BASE} (${channel})`);
  const login = await api('POST', '/api/auth/login', { userName: user, password });
  assert.equal(login.status, 200);
  bearer = login.json.accessToken;

  const p = await newPage();
  await step('Camera permission denied is explained, and "Try again" recovers once it is allowed', async () => {
    await p.goto(BASE);
    await p.evaluate(() => sessionStorage.setItem('test.camera', 'NotAllowedError'));
    await p.click('[data-testid="start-capture"]');
    await errorVeil(p, /permission was denied/i);
    await p.evaluate(() => sessionStorage.removeItem('test.camera'));
    await p.locator('.veil-error button', { hasText: 'Try again' }).click();
    await waitForCamera(p);
  });

  await step('A disconnected camera is reported, and is picked up again when it returns without a click', async () => {
    await p.evaluate(() => {
      sessionStorage.setItem('test.camera', 'NotFoundError');
      window.__track.stop();
      window.__track.dispatchEvent(new Event('ended'));
    });
    await errorVeil(p, /disconnected|stopped/i);
    await p.evaluate(() => {
      sessionStorage.removeItem('test.camera');
      navigator.mediaDevices.dispatchEvent(new Event('devicechange'));
    });
    await waitForCamera(p);
    assert.equal(await p.locator('.veil-error').count(), 0);
  });

  const detailOf = async (page) => (await api('GET', `/api/admin/sessions/${(await sessionOf(page)).id}`)).json;
  const eventsOf = async (page) => (await detailOf(page)).events.map((e) => e.eventType);
  const count = (list, value) => list.filter((x) => x === value).length;

  await step('An unreadable document: manual shutter after 90 s, one upload for a double click, then held for a person', async () => {
    await useCard(p, 'UNREADABLE');
    const from = Date.now();
    await waitStatus(p, /recogni[sz]e|read/);
    assert.equal(await p.locator('[data-testid="capture"]').count(), 0, 'no shutter at first');
    await p.locator('[data-testid="capture"]').waitFor({ timeout: 120000 });
    const waited = (Date.now() - from) / 1000;
    console.log(`    manual shutter appeared ${Math.round(waited)} s after the card was shown`);
    assert.ok(waited > 75, `too early: ${waited} s`);
    assert.equal(p.uploads, 0, 'nothing unreadable was uploaded automatically');
    await p.screenshot({ path: join(artifacts, 'fail-01-manual-fallback.png') });
    await p.locator('[data-testid="capture"]').dblclick();
    // No retry loop: the default journey goes on to the back (taken automatically) and then to the selfie.
    await p.locator('[data-testid="selfie-assist"]').waitFor({ timeout: 120000 });
    assert.equal(p.uploads, 2, 'the manual front and the automatic back, nothing twice');
    const trail = await eventsOf(p);
    assert.equal(count(trail, 'CAPTURE_MANUAL_FALLBACK'), 1, 'one manual upload for a double click');
    assert.equal(count(trail, 'DOCUMENT_CAPTURED'), 2);
    p.taken = p.uploads;
    await p.screenshot({ path: join(artifacts, 'fail-02-held-for-a-person.png') });
  });

  let session;
  await step('No face in the picture: nothing is captured, and "ask a person" sends the case to review', async () => {
    await useCard(p, 'UNREADABLE');
    await waitStatus(p, /face/);
    assert.equal(p.uploads, p.taken);
    await p.locator('[data-testid="selfie-assist"]').click();
    await p.locator('[data-testid="new-session"]').waitFor({ timeout: 90000 });
    session = await sessionOf(p);
    assert.equal((await detailOf(p)).state.status, 'MANUAL_REVIEW');
  });

  await step('"Ask a person" during document capture records the request and never passes the case by itself', async () => {
    const d = await newPage();
    await d.goto(BASE);
    await d.click('[data-testid="start-capture"]');
    await waitForCamera(d);
    await useCard(d, 'UNREADABLE');
    await d.locator('[data-testid="document-assist"]').click();
    await d.locator('[data-testid="selfie-assist"]').waitFor({ timeout: 120000 }); // the back is taken, then the selfie is asked for
    const detail = await detailOf(d);
    const trail = detail.events.map((e) => e.eventType);
    assert.equal(count(trail, 'ASSISTED_REVIEW_REQUESTED'), 1);
    assert.equal(count(trail, 'DOCUMENT_CAPTURED'), 2, 'both sides are kept as evidence');
    assert.notEqual(detail.state.status, 'PASSED');
    await d.context().close();
  });

  await step('Processing service outage: it is said on screen, nothing is saved, and capture resumes by itself', async () => {
    const o = await newPage();
    await o.goto(BASE);
    await o.click('[data-testid="start-capture"]');
    await waitForCamera(o);
    await useCard(o, 'AADHAAR_FRONT');
    await autoCaptured(o, 'aadhaar front');
    const taken = o.uploads;
    await waitForCamera(o);
    stopProcessing();
    processingDown = true;
    await useCard(o, 'AADHAAR_BACK');
    await waitStatus(o, /not available|unavailable/, 90000);
    assert.equal(o.uploads, taken, 'nothing uploaded while the service was down');
    await o.screenshot({ path: join(artifacts, 'fail-03-service-outage.png') });
    await startProcessing();
    await autoCaptured(o, 'aadhaar back', { timeout: 200000 });
    await o.context().close();
  });

  const admin = await newPage();
  const open = async () => {
    await admin.goto(`${BASE}/admin/sessions/${session.id}`);
    await admin.locator('[data-testid="retention"]').waitFor({ timeout: 30000 });
  };
  const retention = () => admin.locator('[data-testid="retention"]').getAttribute('data-state');

  await step('Reviewer sees the assisted and manual captures, and no retention warning while the case is open', async () => {
    await admin.goto(`${BASE}/admin/login`);
    await admin.fill('#userName', user);
    await admin.fill('#password', password);
    await admin.click('button[type="submit"]');
    await admin.locator('h1', { hasText: 'Dashboard' }).waitFor();
    await open();
    await admin.locator('text=Event timeline').waitFor();
    for (const code of ['CAPTURE_MANUAL_FALLBACK', 'ASSISTED_REVIEW_REQUESTED'])
      assert.ok((await admin.locator('code', { hasText: code }).count()) > 0, `${code} not in the timeline`);
    assert.equal(await admin.locator('[data-testid="raw-image-warning"]').count(), 0);
  });

  await step('Deletion that fails after the decision is shown as a failure', async () => {
    const files = evidenceFiles(session.id);
    assert.ok(files.length >= 3, `expected stored images, found ${files.length}`);
    for (const f of files) chmodSync(f, 0o444);
    const decision = await api('POST', `/api/reviews/${session.id}/actions`, { action: 'APPROVE', comment: 'Synthetic failure-path test' });
    assert.equal(decision.status, 200, JSON.stringify(decision.json));
    await open();
    await admin.locator('[data-testid="raw-image-warning"]').waitFor({ timeout: 30000 });
    assert.equal(await retention(), 'PURGE_FAILED');
    await admin.screenshot({ path: join(artifacts, 'fail-04-purge-failed.png'), fullPage: true });
    await admin.goto(`${BASE}/admin`);
    await admin.locator('[data-testid="purge-failures"]').waitFor({ timeout: 30000 });
  });

  await step('The retry succeeds once the files can be deleted, and the warning goes away', async () => {
    for (const f of evidenceFiles(session.id)) chmodSync(f, 0o666);
    const until = Date.now() + 8 * 60000;
    for (;;) {
      await open();
      if ((await retention()) === 'PURGED') break;
      assert.ok(Date.now() < until, `still ${await retention()}`);
      await admin.waitForTimeout(10000);
    }
    assert.equal(await admin.locator('[data-testid="raw-image-warning"]').count(), 0);
    assert.equal(evidenceFiles(session.id).length, 0, 'no stored image is left');
  });

  await step('An abandoned session expires, says so, and a new one can be started', async () => {
    const q = await newPage();
    await q.goto(BASE);
    await q.click('[data-testid="start-capture"]');
    await waitForCamera(q);
    const mine = await sessionOf(q);
    assert.match(mine.id, /^[0-9a-f-]{36}$/i);
    const sql = spawnSync('sqlcmd', ['-b', '-S', '(localdb)\\MSSQLLocalDB', '-d', 'EKyc_OcrDemo', '-I', '-Q',
      `SET NOCOUNT ON; UPDATE KycSessions SET UpdatedAt = DATEADD(hour, -2, UpdatedAt) WHERE Id = '${mine.id}'`], { encoding: 'utf8' });
    assert.equal(sql.status, 0, sql.stdout + sql.stderr);
    await q.locator('[data-testid="session-expired"]').waitFor({ timeout: 120000 });
    await q.locator('[data-testid="new-session"]').click();
    await q.locator('[data-testid="start-capture"]').click();
    await waitForCamera(q);
    assert.notEqual((await sessionOf(q)).id, mine.id);
  });
} catch {
  exitCode = 1;
} finally {
  if (processingDown) await startProcessing().catch(() => {});
  await browser.close();
  console.log(`\n${results.filter(Boolean).length}/${results.length} steps passed`);
  process.exit(exitCode);
}
