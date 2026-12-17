// Owner decision D21 in a real browser: choose ONE of Aadhaar, PAN or passport, capture it, head-movement challenge, result.
// Angular -> ASP.NET Core API -> Python service (real OCR and face detector) -> SQL.
//
// DISPOSABLE STACK ONLY (tests/p0-e2e): web 4310, API 5190. SYNTHETIC pictures only: the point where the page copies a video
// frame to its capture canvas is given a fictitious card carrying a cartoon portrait, or a cartoon face. It is not a camera
// test and shows nothing about accuracy on real documents or faces.
//
// Start the stack with Liveness__Enabled=true and Liveness__BlinkExperimental=true, then:
//   cd tests/system && node one-document.e2e.mjs      (EKYC_UI_URL, EKYC_API_URL, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD set)
import { chromium } from 'playwright-core';
import { autoCaptured, waitStatus, watchUploads, stableCamera } from './auto-capture.mjs';
import { spawn, spawnSync } from 'node:child_process';
import { appendFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const BASE = process.env.EKYC_UI_URL;
const API = process.env.EKYC_API_URL;
assert.ok(BASE?.endsWith(':4310') && API?.endsWith(':5190'), 'run this against the disposable P0 stack only (tests/p0-e2e)');
const admin = [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
assert.ok(admin.every(Boolean), 'set the administrator credentials');

const artifacts = join(here, 'artifacts', 'one-document');
const samples = join(artifacts, 'samples');
mkdirSync(samples, { recursive: true });
const python = join(root, 'ai-engine', '.venv', 'Scripts', 'python.exe');
const made = spawnSync(python, ['-c', [
  'import sys; from pathlib import Path',
  'from tests.fixtures.synthetic_cards import card_bytes; from tests.fixtures.synthetic_faces import face_jpeg',
  'from tests.fixtures.synthetic_portraits import PHOTO, card_jpeg, card_with_portraits',
  'from PIL import ImageFilter',
  'out = Path(sys.argv[1])',
  'from PIL import Image, ImageEnhance; import io',
  // The drawn passport page is near-white, which the capture check rightly reads as glare; the test picture is dimmed.
  'def dim(raw, name): ImageEnhance.Brightness(Image.open(io.BytesIO(raw))).enhance(0.86).save(out / name, "JPEG", quality=92)',
  '(out / "aadhaar_front.jpg").write_bytes(card_jpeg("AADHAAR"))',
  '(out / "aadhaar_back.jpg").write_bytes(card_bytes("AADHAAR", "BACK"))',
  '(out / "pan.jpg").write_bytes(card_jpeg("PAN"))',
  '(out / "pan_nophoto.jpg").write_bytes(card_jpeg("PAN", []))',
  'dim(card_jpeg("PASSPORT"), "passport_info.jpg")',
  'dim(card_bytes("PASSPORT", "BACK"), "passport_address.jpg")',
  // A second face of the same size, a face where the type carries none, and a softened picture, for each choice.
  'SECOND = {"AADHAAR": (700, 170, 221, 265), "PAN": (60, 210, 221, 265), "PASSPORT": (300, 170, 221, 265)}',
  'ELSEWHERE = {"AADHAAR": (390, 170, 221, 265), "PAN": (390, 210, 221, 265), "PASSPORT": (700, 170, 221, 265)}',
  'def save(img, name):',
  '    b = io.BytesIO(); img.save(b, "JPEG", quality=92); (out / name).write_bytes(b.getvalue())',
  'def dimmed(kind, img, name):',
  '    b = io.BytesIO(); img.save(b, "JPEG", quality=92); dim(b.getvalue(), name) if kind == "PASSPORT" else (out / name).write_bytes(b.getvalue())',
  'for kind in ("AADHAAR", "PAN", "PASSPORT"):',
  '    k = kind.lower()',
  '    dimmed(kind, card_with_portraits(kind, [PHOTO[kind], SECOND[kind]]), f"{k}_ambiguous.jpg")',
  '    dimmed(kind, card_with_portraits(kind, [ELSEWHERE[kind]]), f"{k}_elsewhere.jpg")',
  '    dimmed(kind, card_with_portraits(kind).filter(ImageFilter.GaussianBlur(float(__import__("os").environ.get("SOFT", "2.2")))), f"{k}_soft.jpg")',
  'for n, kw in (("centre", {}), ("closed", {"eyes_closed": True}), ("left", {"yaw": 1.1}), ("right", {"yaw": -1.2})):',
  '    (out / f"face_{n}.jpg").write_bytes(face_jpeg(scale=0.85, **kw))',
].join('\n'), samples], { cwd: join(root, 'ai-engine'), encoding: 'utf8' });
if (made.status !== 0) throw new Error(`sample generation failed: ${made.stderr}`);
const dataUrl = (name) => `data:image/jpeg;base64,${readFileSync(join(samples, `${name}.jpg`)).toString('base64')}`;
const FACES = ['face_centre', 'face_closed', 'face_left', 'face_right'];

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({ channel, headless: !process.env.HEADED, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] });
const results = [];
async function step(name, fn) {
  const t = Date.now();
  try { await fn(); results.push({ name, result: 'PASSED' }); console.log(`  ✔ ${name} (${Date.now() - t} ms)`); }
  catch (e) {
    results.push({ name, result: 'FAILED', error: e.message.split('\n')[0] });
    console.log(`  ✘ ${name}\n    ${e.message.split('\n').slice(0, 8).join('\n    ')}`);
    for (const [i, p] of browser.contexts().flatMap((c) => c.pages()).entries()) {
      if (p.isClosed()) continue;
      await p.screenshot({ path: join(artifacts, `failure-${i}.png`) }).catch(() => {});
      console.log(`    screen ${i}:`, (await p.locator('body').innerText().catch(() => '')).replace(/\s+/g, ' ').slice(-700));
    }
    throw e;
  }
}

const signInApi = async ([userName, password]) => {
  const r = await fetch(`${API}/api/auth/login`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ userName, password }) });
  assert.equal(r.status, 200, `sign-in of ${userName}`);
  return { authorization: `Bearer ${(await r.json()).accessToken}` };
};
const adminAuth = await signInApi(admin);
const call = async (method, path, body) => {
  const r = await fetch(`${API}${path}`, { method, headers: { ...adminAuth, ...(body ? { 'content-type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
  const text = await r.text();
  assert.ok(r.ok, `${method} ${path}: ${r.status} ${text.slice(0, 300)}`);
  return text ? JSON.parse(text) : null;
};

const id = (p, t) => p.locator(`[data-testid="${t}"]`);
async function newApplicant() {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1100 }, permissions: ['camera'] });
  await stableCamera(context, channel);
  await context.addInitScript(() => {
    window.__subject = { mode: 'card', card: null, faces: {}, frames: 0 };
    const draw = CanvasRenderingContext2D.prototype.drawImage;
    function pose(s) {
      const text = document.querySelector('[data-testid="liveness-instruction"]')?.textContent?.trim() ?? '';
      if (text !== s.instruction) { s.instruction = text; s.since = 0; }
      const n = s.since++;
      if (/head left/i.test(text)) return s.faces.face_left;
      if (/head right/i.test(text)) return s.faces.face_right;
      if (/blink/i.test(text)) return n % 8 >= 2 && n % 8 < 5 ? s.faces.face_closed : s.faces.face_centre;
      return s.faces.face_centre;
    }
    CanvasRenderingContext2D.prototype.drawImage = function (...args) {
      draw.apply(this, args);
      const s = window.__subject;
      if (!(args[0] instanceof HTMLVideoElement)) return;
      const img = s.mode === 'card' ? s.card : pose(s);
      if (!img) return;
      const { width: w, height: h } = this.canvas;
      const k = Math.min(w / img.naturalWidth, h / img.naturalHeight);
      const dx = s.mode === 'card' ? 0 : (s.frames % 4) * 2;
      const dy = s.mode === 'card' ? 0 : (s.frames % 3);
      s.frames++;
      this.fillStyle = '#6b6259'; this.fillRect(0, 0, w, h);
      draw.call(this, img, (w - img.naturalWidth * k) / 2 + dx, (h - img.naturalHeight * k) / 2 + dy, img.naturalWidth * k, img.naturalHeight * k);
    };
  });
  const page = await context.newPage();
  watchUploads(page);
  page.errors = [];
  page.on('pageerror', (e) => page.errors.push(e.message));
  await page.goto(BASE);
  const faces = Object.fromEntries(FACES.map((n) => [n, dataUrl(n)]));
  await page.evaluate(async (urls) => {
    for (const [name, url] of Object.entries(urls)) { const img = new Image(); img.src = url; await img.decode(); window.__subject.faces[name] = img; }
  }, faces);
  await id(page, 'start-capture').click();
  // The browser's fake camera sometimes refuses at start-up (known, environmental). "Try again" is what an applicant would press.
  for (let attempt = 0; ; attempt++) {
    if (await id(page, 'document-choice').waitFor({ timeout: 30000 }).then(() => true, () => false)) break;
    assert.ok(attempt < 3 && (await page.locator('.veil-error').count()), 'the page did not reach the document choice');
    console.log('    ! the camera refused at start-up; "Try again"');
    await page.locator('.veil-error button', { hasText: 'Try again' }).click();
  }
  return page;
}
const showCard = (page, name) => page.evaluate(async (url) => {
  const img = new Image(); img.src = url; await img.decode(); window.__subject.card = img; window.__subject.mode = 'card';
}, dataUrl(name));
const sessionOf = (page) => page.evaluate(() => JSON.parse(sessionStorage.getItem('ekyc.session')));

let recoveries = 0;
async function recoverCamera(page, label) {
  const veil = page.locator('.veil-error');
  if (!(await veil.count())) return;
  const text = (await veil.innerText()).replace(/\s+/g, ' ');
  // The browser's fake camera ends its own track or refuses to open; both are environmental and "Try again" is the applicant's remedy.
  assert.match(text, /disconnected or stopped|no suitable camera|in use by another/i, `${label}: ${text}`);
  assert.ok(++recoveries <= 12, 'the fake camera dropped too often to trust this run');
  console.log(`    ! ${label}: the browser ended the camera track; "Try again" #${recoveries}`);
  await veil.locator('button', { hasText: 'Try again' }).click();
}
const captured = (page, label) => autoCaptured(page, label, { onCameraError: recoverCamera });

/** Capture, challenge, result; returns what was recorded about the case. */
async function journey(requirement, pictures) {
  const page = await newApplicant();
  // A card is in front of the camera before anything is chosen: nothing may be captured.
  await showCard(page, pictures[0]);
  await page.waitForTimeout(4000);
  assert.equal(page.uploads, 0, 'something was captured before the applicant chose a document');
  assert.equal(await page.locator('[data-testid^="choose-document-"]').count(), 3);
  await id(page, `choose-document-${requirement}`).click();
  const chosen = { AADHAAR_ID: /aadhaar/i, PAN_ID: /pan/i, PASSPORT_ID: /passport/i }[requirement];
  assert.match(await id(page, 'requirement-next').innerText(), chosen, 'the screen asks for a document that was not chosen');
  for (const [i, picture] of pictures.entries()) {
    await showCard(page, picture);
    await captured(page, picture);
    if (i < pictures.length - 1) await page.waitForTimeout(500);
  }
  await page.evaluate(() => { window.__subject.mode = 'cooperative'; });
  for (const until = Date.now() + 180000; Date.now() < until && !(await id(page, 'result-panel').count());) {
    await recoverCamera(page, `${requirement} challenge`);
    await page.waitForTimeout(500);
  }
  await id(page, 'result-panel').waitFor({ timeout: 1000 });
  const screen = (await id(page, 'result-panel').innerText()).replace(/\s+/g, ' ');
  assert.match(screen, /review/i);
  assert.doesNotMatch(screen, /\b(APPROVED|REJECTED|LIVE_CONFIRMED)\b/);
  assert.doesNotMatch(screen, /selfie matched/i);
  assert.deepEqual(page.errors, []);
  await page.screenshot({ path: join(artifacts, `${requirement}-${pictures[0]}.png`), fullPage: true });
  const sessionId = (await sessionOf(page)).id;
  await page.context().close();
  const assessed = (await call('GET', `/api/reviews/${sessionId}/assessments`)).items.map((i) => i.assessment);
  const detail = await call('GET', `/api/admin/sessions/${sessionId}`);
  assert.ok(!['APPROVED', 'REJECTED'].includes(detail.state.reviewStatus));
  return { sessionId, assessed, detail };
}
const only = (assessed, type) => {
  const found = assessed.filter((a) => a.assessmentType === type);
  assert.equal(found.length, 1, `${type}: ${found.length} records`);
  return found[0];
};

let originalDefault = null;
let exit = 0;
try {
  console.log(`E-KYC one-document journey against ${BASE} (${channel}), synthetic pictures only`);
  await step('Setup: make the seeded one-document workflow the default for this run', async () => {
    const definitions = await call('GET', '/api/workflows/definitions');
    originalDefault = definitions.find((d) => d.isDefault)?.id;
    const choice = definitions.find((d) => d.code === 'ONE_IDENTITY_DOCUMENT');
    assert.ok(choice, 'the workflow is not seeded');
    if (!choice.isDefault) await call('POST', `/api/workflows/definitions/${choice.id}/default`);
  });

  let passportCase;
  for (const [requirement, pictures, page] of [
    ['AADHAAR_ID', ['aadhaar_front', 'aadhaar_back'], 'FRONT'],
    ['PAN_ID', ['pan'], 'FRONT'],
    ['PASSPORT_ID', ['passport_info', 'passport_address'], 'INFO_PAGE'],
  ]) {
    await step(`${requirement}: chosen alone, photograph located, face comparison unavailable, waits for a person`, async () => {
      const { sessionId, assessed } = await journey(requirement, pictures);
      const extraction = only(assessed, 'PORTRAIT_EXTRACTION');
      console.log(`    photograph: ${extraction.outcome} ${extraction.reasonCode} (${extraction.configurationVersion})`);
      assert.equal(extraction.reasonCode, 'PORTRAIT_FOUND_METHOD_NOT_APPROVED');
      assert.equal(extraction.portraitInputs.sourcePageKey, page);
      const match = only(assessed, 'FACE_MATCH');
      console.log(`    face comparison: ${match.outcome} ${match.reasonCode}`);
      assert.deepEqual([match.outcome, match.reasonCode], ['UNAVAILABLE', 'MODEL_UNAVAILABLE']);
      assert.equal(match.portraitInputs.sourceEvidenceRef, extraction.portraitInputs.sourceEvidenceRef);
      assert.ok(match.portraitInputs.selfieEvidenceRef);
      assert.ok(assessed.every((a) => !a.requirementKey || a.requirementKey === requirement), 'another document was asked for');
      if (requirement === 'PASSPORT_ID') passportCase = sessionId;
    });
  }

  await step('A PAN card without a photograph is reported as such and still ends with a person', async () => {
    const { assessed } = await journey('PAN_ID', ['pan_nophoto']);
    const extraction = only(assessed, 'PORTRAIT_EXTRACTION');
    console.log(`    photograph: ${extraction.outcome} ${extraction.reasonCode}`);
    assert.deepEqual([extraction.outcome, extraction.reasonCode], ['INCONCLUSIVE', 'PORTRAIT_NOT_FOUND']);
    assert.notEqual(only(assessed, 'FACE_MATCH').outcome, 'PASSED');
  });

  // ---- Every choice, every portrait outcome: ambiguous, a face where the layout does not carry one, a soft picture. ----
  const second = { AADHAAR_ID: 'aadhaar_back', PAN_ID: null, PASSPORT_ID: 'passport_address' };
  for (const [requirement, key] of [['AADHAAR_ID', 'aadhaar'], ['PAN_ID', 'pan'], ['PASSPORT_ID', 'passport']]) {
    for (const [variant, check] of [
      ['ambiguous', (x) => assert.deepEqual([x.outcome, x.reasonCode], ['INCONCLUSIVE', 'MULTIPLE_PORTRAIT_FACES'])],
      ['elsewhere', (x) => assert.deepEqual([x.outcome, x.reasonCode], ['UNSUPPORTED', 'PORTRAIT_LAYOUT_UNSUPPORTED'])],
      ['soft', (x) => { assert.notEqual(x.outcome, 'PASSED'); assert.notEqual(x.reasonCode, 'PORTRAIT_FOUND_METHOD_NOT_APPROVED'); }],
    ]) {
      await step(`${requirement}: ${variant} photograph is reported as such and still ends with a person`, async () => {
        const { assessed } = await journey(requirement, [`${key}_${variant}`, second[requirement]].filter(Boolean));
        const extraction = only(assessed, 'PORTRAIT_EXTRACTION');
        console.log(`    photograph: ${extraction.outcome} ${extraction.reasonCode}`);
        check(extraction);
        const match = only(assessed, 'FACE_MATCH');
        assert.notEqual(match.outcome, 'PASSED');
        assert.ok(assessed.every((a) => a.outcome !== 'PASSED'), 'nothing may pass');
      });
    }
  }

  // ---- The processing service goes away while the applicant is capturing. ----
  const stateDir = join(root, 'tests', 'p0-e2e', '.state');
  const pidFile = join(stateDir, 'pids.txt');
  let processingPid = Number(readFileSync(pidFile, 'utf8').split(/\r?\n/)[0]); // stack.ps1 starts it first
  let processingDown = false;
  async function startProcessing() {
    const child = spawn(python, ['main.py'], {
      cwd: join(root, 'ai-engine'), detached: true, stdio: 'ignore',
      env: { ...process.env, EKYC_AI_PORT: '8110', PYTHONUNBUFFERED: '1', EKYC_SYNTHETIC_TEST_MODE: 'true',
        EKYC_SERVICE_KEY: readFileSync(join(stateDir, 'service.key'), 'utf8').trim() },
    });
    child.unref();
    processingPid = child.pid;
    appendFileSync(pidFile, `${child.pid}\r\n`); // so that "stack.ps1 stop" ends it too
    for (let i = 0; i < 240; i++) {
      if (await fetch('http://127.0.0.1:8110/api/v1/ocr/readiness').then((r) => r.ok, () => false)) { processingDown = false; return; }
      await new Promise((r) => setTimeout(r, 1000));
    }
    throw new Error('the processing service did not come back');
  }
  globalThis.__restore = async () => { if (processingDown) await startProcessing().catch(() => {}); };

  await step('Processing service outage while reading a document: said on screen, nothing saved, capture resumes, case reaches a person', async () => {
    const page = await newApplicant();
    await id(page, 'choose-document-PAN_ID').click();
    await showCard(page, 'pan');
    await page.waitForSelector('[data-testid="auto-capture"]', { state: 'visible', timeout: 60000 });
    spawnSync('taskkill.exe', ['/PID', String(processingPid), '/T', '/F']);
    processingDown = true;
    await waitStatus(page, /not available|unavailable/i, 120000);
    assert.equal(page.uploads, 0, 'nothing may be uploaded while the service is down');
    await page.screenshot({ path: join(artifacts, 'outage.png') });
    await startProcessing();
    await captured(page, 'pan after the outage');
    await page.evaluate(() => { window.__subject.mode = 'cooperative'; });
    for (const until = Date.now() + 180000; Date.now() < until && !(await id(page, 'result-panel').count());) {
      await recoverCamera(page, 'outage challenge');
      await page.waitForTimeout(500);
    }
    await id(page, 'result-panel').waitFor({ timeout: 1000 });
    assert.doesNotMatch(await id(page, 'result-panel').innerText(), /\b(APPROVED|REJECTED)\b/);
    await page.context().close();
  });

  // ---- Expiry and retry. The disposable database is the only one touched. ----
  await step('An abandoned session expires, says so, and a new one offers the same choice again', async () => {
    const page = await newApplicant();
    await id(page, 'choose-document-AADHAAR_ID').click();
    const mine = await sessionOf(page);
    const sql = spawnSync('sqlcmd', ['-b', '-S', '(localdb)\\EKycP0E2E', '-d', 'EKyc_P0E2E', '-I', '-Q',
      `SET NOCOUNT ON; UPDATE KycSessions SET UpdatedAt = DATEADD(hour, -3, UpdatedAt) WHERE Id = '${mine.id}'`], { encoding: 'utf8' });
    assert.equal(sql.status, 0, sql.stdout + sql.stderr);
    await id(page, 'session-expired').waitFor({ timeout: 120000 });
    await id(page, 'new-session').click();
    await id(page, 'start-capture').click();
    await id(page, 'document-choice').waitFor({ timeout: 30000 });
    assert.notEqual((await sessionOf(page)).id, mine.id);
    assert.equal(await page.locator('[data-testid^="choose-document-"]').count(), 3);
    await page.context().close();
  });

  await step('Reviewer: each check is its own finding, and a rejection needs a reason and leaves the case rejected', async () => {
    const queue = await call('GET', '/api/reviews/queue');
    const target = (queue.items ?? queue)[0];
    assert.ok(target, 'no case is waiting');
    const sid = target.sessionId ?? target.id;
    const labels = (await call('GET', `/api/reviews/${sid}/assessments`)).items.map((i) => i.label);
    console.log(`    findings: ${labels.join(' | ')}`);
    for (const pattern of [/text|reading/i, /photograph/i, /liveness|challenge/i, /attack/i, /replay|injection/i, /face match/i])
      assert.ok(labels.some((l) => pattern.test(l)), `no separate finding for ${pattern}`);
    const detail = await call('GET', `/api/admin/sessions/${sid}`);
    const refs = detail.evidence.filter((e) => e.isCurrent && !e.deletedAt).map((e) => e.id);
    const weak = await fetch(`${API}/api/reviews/${sid}/actions`, { method: 'POST', headers: { ...adminAuth, 'content-type': 'application/json' }, body: JSON.stringify({ action: 'REJECT', comment: 'no' }) });
    assert.ok(weak.status >= 400, 'a rejection without a reason category and a real explanation must be refused');
    await call('POST', `/api/reviews/${sid}/actions`, { action: 'REJECT', comment: 'Photograph could not be established from the document and the biometric comparison was unavailable.', reasonCategory: 'BIOMETRIC', evidenceRefs: refs });
    const after = await call('GET', `/api/admin/sessions/${sid}`);
    assert.equal(after.state.reviewStatus, 'REJECTED');
  });

  await step('Reviewer: sees the photograph and the comparison as separate findings', async () => {
    const page = await (await browser.newContext({ viewport: { width: 1440, height: 1400 } })).newPage();
    await page.goto(`${BASE}/admin/login`);
    await page.fill('#userName', admin[0]);
    await page.fill('#password', admin[1]);
    await page.click('button[type="submit"]');
    await id(page, 'nav-reviews').waitFor();
    await page.goto(`${BASE}/admin/sessions/${passportCase}`);
    await id(page, 'assessments').waitFor();
    const assessments = (await id(page, 'assessments').innerText()).replace(/\s+/g, ' ');
    assert.match(assessments, /Document photograph/i);
    assert.match(assessments, /Face match/i);
    assert.match(await id(page, 'face-comparisons').innerText(), /Located[\s\S]*no approved matching model/i);
    await page.screenshot({ path: join(artifacts, 'reviewer.png'), fullPage: true });
    await page.context().close();
  });
} catch (e) {
  exit = 1;
  console.log('FAILED:', e.message.split('\n')[0]);
} finally {
  await globalThis.__restore?.();
  if (originalDefault) await call('POST', `/api/workflows/definitions/${originalDefault}/default`).catch((e) => console.log(e.message));
  writeFileSync(join(artifacts, 'results.json'), JSON.stringify(results, null, 2));
  await Promise.race([browser.close(), new Promise((r) => setTimeout(r, 15000))]);
  console.log(`${recoveries} fake-camera recoveries`);
  console.log(`${results.filter((r) => r.result === 'PASSED').length}/${results.length} steps passed`);
  process.exit(exit);
}
