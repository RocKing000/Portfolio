// Hardware validation: drives the real Angular journey with the machine's PHYSICAL webcam in real Chrome.
// No fake-device flags. Run on a machine with a webcam, with the stack running (launcher/Start-KYC.bat):
//   node tests/hardware/real-webcam.e2e.mjs
//
// Privacy: the captured frames show whatever is in front of the camera. This script takes NO screenshots,
// prints no image data, and deletes every image it uploaded (Administrator deletion API) before it exits.
// Results (PASS / FAIL / UNVERIFIED, with the reason) are written to tests/hardware/results/.
import { createRequire } from 'node:module';
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const { chromium } = createRequire(join(root, 'tests', 'system', 'package.json'))('playwright-core');
const BASE = process.env.EKYC_UI_URL ?? 'http://localhost:4200';
const channel = process.env.EKYC_BROWSER ?? 'chrome';
const headless = !process.env.HEADED;

const results = [];
const record = (id, name, status, detail) => {
  results.push({ id, name, status, detail });
  console.log(`  ${{ PASS: '✔', FAIL: '✘', UNVERIFIED: '?' }[status]} [${status}] ${name}\n      ${detail}`);
};
const sessionsToClean = new Map(); // session id -> applicant token

/** Init script: remembers every MediaStreamTrack the page opens so cleanup can be checked from outside. */
function trackRecorder() {
  window.__tracks = [];
  const gum = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
  navigator.mediaDevices.getUserMedia = async (c) => {
    const s = await gum(c);
    window.__tracks.push(...s.getVideoTracks());
    return s;
  };
}

async function launch() {
  // A separate browser process per call: holding the camera in one and requesting it in another
  // reproduces two applications competing for the device.
  return chromium.launch({ channel, headless });
}

async function journeyPage(browser, { grant = true } = {}) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 }, permissions: grant ? ['camera'] : [] });
  await context.addInitScript(trackRecorder);
  const page = await context.newPage();
  await page.goto(BASE);
  return page;
}

const cameraChip = (page) => page.getAttribute('[data-camera]', 'data-camera');
const trackInfo = (page) => page.evaluate(() => window.__tracks.map((t) => ({ label: t.label, state: t.readyState, ...t.getSettings() }))
  .map(({ label, state, width, height, frameRate }) => ({ label, state, width, height, frameRate })));

async function startJourney(page) {
  await page.click('[data-testid="start-capture"]');
  const stored = await page.waitForFunction(() => JSON.parse(sessionStorage.getItem('ekyc.session') ?? 'null'), null, { timeout: 15000 })
    .then((h) => h.jsonValue()).catch(() => null);
  if (stored?.id) sessionsToClean.set(stored.id, stored.token);
  await page.waitForFunction(() => {
    const s = document.querySelector('[data-camera]')?.getAttribute('data-camera');
    return s && s !== 'requesting' && s !== 'idle';
  }, null, { timeout: 30000 }).catch(() => undefined);
  return cameraChip(page);
}

async function captureAndConfirm(page) {
  await page.locator('[data-testid="capture"]').waitFor({ state: 'visible', timeout: 30000 });
  await page.click('[data-testid="capture"]');
  await page.locator('[data-testid="confirm"]').waitFor({ state: 'visible', timeout: 10000 });
  const preview = await page.evaluate(() => {
    const img = document.querySelector('img.preview');
    return img ? { width: img.naturalWidth, height: img.naturalHeight, live: !!document.querySelector('video')?.srcObject } : null;
  });
  await page.click('[data-testid="confirm"]');
  return preview;
}

/** Waits for the next capture prompt, a retry veil or the result; clicks through retries (real scenes vary). */
async function nextState(page) {
  return Promise.race([
    page.locator('[data-testid="result-panel"]').waitFor({ timeout: 45000 }).then(() => 'result', () => 'timeout'),
    page.locator('[data-testid="retry"]').waitFor({ timeout: 45000 }).then(() => 'retry', () => 'timeout'),
    page.locator('[data-testid="capture"]').waitFor({ state: 'visible', timeout: 45000 }).then(() => 'capture', () => 'timeout'),
  ]);
}

function adminCredentials() {
  if (process.env.EKYC_ADMIN_USER && process.env.EKYC_ADMIN_PASSWORD) return [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
  const file = join(root, '.local', 'dev-credentials.txt');
  const m = existsSync(file) ? [...readFileSync(file, 'utf8').matchAll(/^(\S+) \/ (\S+)\s+\(role: Administrator\)/gm)].at(-1) : null;
  return m ? [m[1], m[2]] : null;
}

/** Deletes every image uploaded by this run. Sessions still open are cancelled; pending reviews are rejected first. */
async function cleanup() {
  const creds = adminCredentials();
  if (!creds || sessionsToClean.size === 0) return { deleted: 0, sessions: sessionsToClean.size, note: creds ? '' : 'no admin credentials' };
  const login = await fetch(`${BASE}/api/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ userName: creds[0], password: creds[1] }) });
  const auth = { Authorization: `Bearer ${(await login.json()).accessToken}`, 'Content-Type': 'application/json' };
  let deleted = 0;
  const problems = [];
  for (const [sid, token] of sessionsToClean) {
    let detail = await (await fetch(`${BASE}/api/admin/sessions/${sid}`, { headers: auth })).json();
    const st = detail.state;
    if (st.reviewStatus === 'PENDING') {
      await fetch(`${BASE}/api/reviews/${sid}/actions`, { method: 'POST', headers: auth, body: JSON.stringify({ action: 'REJECT', comment: 'Hardware test session - closed for image deletion' }) });
    } else if (!st.isTerminal) {
      await fetch(`${BASE}/api/kyc/sessions/${sid}/cancel`, {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'X-KYC-Session-Token': token }, body: JSON.stringify({ reason: 'hardware test cleanup' }),
      });
    }
    detail = await (await fetch(`${BASE}/api/admin/sessions/${sid}`, { headers: auth })).json();
    if (!detail.evidence.some((e) => !e.deletedAt)) continue;
    const r = await fetch(`${BASE}/api/admin/sessions/${sid}/evidence/deletions`, { method: 'POST', headers: auth, body: JSON.stringify({ reason: 'Physical webcam test - real camera images removed' }) });
    if (r.ok) deleted += (await r.json()).deleted;
    else problems.push(`${detail.state.reference}: HTTP ${r.status}`);
  }
  // Independent check on disk: no file of these sessions may remain in local storage.
  const storage = join(root, 'storage');
  const leftovers = [];
  for (const sid of sessionsToClean.keys()) {
    for (const folder of ['documents', 'selfies']) {
      const dir = join(storage, folder, sid.replaceAll('-', ''));
      if (existsSync(dir)) leftovers.push(...readdirSync(dir).map((f) => `${folder}/${f}`));
    }
  }
  if (leftovers.length) problems.push(`${leftovers.length} file(s) still on disk`);
  return { deleted, sessions: [...sessionsToClean.keys()], filesLeftOnDisk: leftovers.length, problems };
}

console.log(`Physical webcam validation against ${BASE} (${channel}, ${headless ? 'headless' : 'headed'})`);
let device = null;

// 1. permission granted + full journey
const browser = await launch();
try {
  const page = await journeyPage(browser);
  const chip = await startJourney(page);
  const tracks = await trackInfo(page);
  device = tracks[0]?.label ?? null;
  const fake = /fake/i.test(device ?? '');
  const playing = await page.evaluate(() => { const v = document.querySelector('video'); return !!v && v.videoWidth > 0 && v.srcObject?.getVideoTracks()[0]?.readyState === 'live'; });
  if (chip === 'active' && playing && device && !fake) {
    record('P1-1', 'Permission granted: physical camera opens and streams into the journey', 'PASS',
      `device "${device}", ${tracks[0].width}x${tracks[0].height} @ ${Math.round(tracks[0].frameRate ?? 0)} fps, camera chip "${chip}"`);
  } else {
    record('P1-1', 'Permission granted: physical camera opens and streams into the journey', 'FAIL', `chip=${chip} playing=${playing} device=${device}`);
    throw new Error('camera did not start');
  }

  // Preview + retake on the real stream.
  await page.locator('[data-testid="capture"]').waitFor({ state: 'visible', timeout: 30000 });
  await page.click('[data-testid="capture"]');
  await page.locator('[data-testid="retake"]').waitFor({ timeout: 10000 });
  const pv = await page.evaluate(() => { const i = document.querySelector('img.preview'); return i ? `${i.naturalWidth}x${i.naturalHeight}` : null; });
  await page.click('[data-testid="retake"]');
  await page.locator('[data-testid="capture"]').waitFor({ state: 'visible', timeout: 10000 });
  const stillLive = (await trackInfo(page)).some((t) => t.state === 'live');
  record('P1-2', 'Preview and retake with the real stream', pv && stillLive ? 'PASS' : 'FAIL',
    `preview ${pv} shown from a real frame; retake returned to the live feed (track live: ${stillLive})`);

  // Document front, back, selfie - each confirmed from a real frame.
  const captured = [];
  let state = 'capture';
  let guard = 0;
  while (state !== 'result' && guard++ < 12) {
    if (state === 'retry') { await page.click('[data-testid="retry"]'); state = await nextState(page); continue; }
    const tag = (await page.locator('.chip-tag').textContent().catch(() => '')).trim() || 'capture';
    const preview = await captureAndConfirm(page);
    captured.push(`${tag} ${preview?.width}x${preview?.height}`);
    state = await nextState(page);
  }
  const kinds = captured.join(', ');
  const sawFront = /FRONT/i.test(kinds), sawBack = /BACK/i.test(kinds), sawSelfie = /SELFIE|FACE/i.test(kinds);
  record('P1-3', 'Document front captured from the physical camera', sawFront ? 'PASS' : 'FAIL', kinds);
  record('P1-4', 'Document back captured from the physical camera', sawBack ? 'PASS' : 'FAIL', kinds);
  record('P1-5', 'Selfie captured from the physical camera (front-facing mode on a single webcam)', sawSelfie && state === 'result' ? 'PASS' : 'FAIL',
    `${kinds}; journey ended with ${state === 'result' ? 'the result panel' : 'no result'} (outcome is simulated; the scene is not a real document)`);

  // Stream cleanup after the journey: every track ended, element detached, and another process can open the camera.
  const after = await trackInfo(page);
  const detached = await page.evaluate(() => !document.querySelector('video')?.srcObject);
  const other = await launch();
  let reopened = 'not tried';
  try {
    const p2 = await journeyPage(other);
    reopened = await p2.evaluate(async () => {
      const s = await navigator.mediaDevices.getUserMedia({ video: true });
      const ok = s.getVideoTracks()[0].readyState;
      s.getTracks().forEach((t) => t.stop());
      return ok;
    }).catch((e) => `error ${e.message}`);
  } finally { await other.close(); }
  const allEnded = after.length > 0 && after.every((t) => t.state === 'ended');
  record('P1-6', 'Stream cleanup after the journey', allEnded && detached && reopened === 'live' ? 'PASS' : 'FAIL',
    `${after.length} track(s) opened during the journey, all ended: ${allEnded}; video detached: ${detached}; a second browser process re-opened the camera: ${reopened}`);

  // Cleanup when the applicant navigates away mid-capture (component destroyed).
  const page3 = await journeyPage(browser);
  await startJourney(page3);
  await page3.locator('[data-testid="capture"]').waitFor({ state: 'visible', timeout: 30000 });
  const before = (await trackInfo(page3)).filter((t) => t.state === 'live').length;
  await page3.evaluate(() => history.pushState({}, '', '/admin/login'));
  await page3.evaluate(() => window.dispatchEvent(new PopStateEvent('popstate')));
  await page3.waitForTimeout(1500);
  const leftLive = (await trackInfo(page3)).filter((t) => t.state === 'live').length;
  record('P1-7', 'Stream cleanup when leaving the journey mid-capture', before > 0 && leftLive === 0 ? 'PASS' : 'FAIL',
    `${before} live track(s) before navigating away, ${leftLive} after`);
  await page3.context().close();
  await page.context().close();
} catch (e) {
  console.log(`  aborted: ${e.message.split('\n')[0]}`);
} finally {
  await browser.close();
}

// 2. permission denied
{
  const b = await launch();
  try {
    const page = await journeyPage(b, { grant: false });
    const chip = await startJourney(page);
    const veil = await page.locator('.veil-error').innerText().catch(() => '');
    record('P1-8', 'Permission denied (browser refuses camera access)', chip === 'denied' && /permission was denied/i.test(veil) ? 'PASS' : 'FAIL',
      `camera chip "${chip}"; error veil: "${veil.split('\n').find((l) => /denied/i.test(l)) ?? veil.slice(0, 80)}"`);
  } finally { await b.close(); }
}

// 3. camera busy (held by another process)
{
  const holder = await launch();
  const b = await launch();
  try {
    const hp = await journeyPage(holder);
    const held = await hp.evaluate(async () => {
      window.__held = await navigator.mediaDevices.getUserMedia({ video: true });
      return window.__held.getVideoTracks()[0].readyState;
    }).catch((e) => `error ${e.name}`);
    const page = await journeyPage(b);
    const chip = await startJourney(page);
    if (held !== 'live') {
      record('P1-9', 'Camera busy (held by another application)', 'UNVERIFIED', `the holder process could not open the camera (${held})`);
    } else if (chip === 'in-use') {
      const veil = await page.locator('.veil-error').innerText().catch(() => '');
      record('P1-9', 'Camera busy (held by another application)', /in use/i.test(veil) ? 'PASS' : 'FAIL', `second process got "in-use": ${veil.replace(/\s+/g, ' ').slice(0, 90)}`);
    } else if (chip === 'active') {
      record('P1-9', 'Camera busy (held by another application)', 'UNVERIFIED',
        'the OS shared the webcam between both processes (Windows camera frame server), so a busy camera could not be produced on this machine; ' +
        'NotReadableError -> "in use" mapping is covered only by the simulated unit test');
    } else {
      record('P1-9', 'Camera busy (held by another application)', 'FAIL', `unexpected camera state "${chip}" while the camera was held elsewhere`);
    }
  } finally { await b.close(); await holder.close(); }
}

// 4. camera unavailable
record('P1-10', 'Camera unavailable (no / disabled device)', 'UNVERIFIED',
  'needs the only webcam to be disabled or unplugged (device manager, administrator rights); not performed. ' +
  'NotFoundError -> "No camera" mapping is covered only by the simulated unit test');

// cleanup of real-camera images
const c = await cleanup().catch((e) => ({ error: e.message }));
console.log(`\n  Real-camera images deleted: ${JSON.stringify(c)}`);

mkdirSync(join(here, 'results'), { recursive: true });
const stamp = new Date().toISOString().replace(/[:.]/g, '-');
const out = join(here, 'results', `real-webcam-${stamp}.json`);
writeFileSync(out, JSON.stringify({ ranAt: new Date().toISOString(), browser: channel, headless, device, results, imageCleanup: c }, null, 2));
const count = (s) => results.filter((r) => r.status === s).length;
console.log(`\n${count('PASS')} passed, ${count('FAIL')} failed, ${count('UNVERIFIED')} unverified. Report: ${out}`);
process.exit(count("FAIL") || c.problems?.length || c.error ? 1 : 0);
