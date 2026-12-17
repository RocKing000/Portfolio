// The whole journey in a real browser: applicant (six stations, two documents, head-movement challenge), failures, then
// reviewer and independent second approver. Angular -> ASP.NET Core API -> Python service -> SQL.
//
// DISPOSABLE STACK ONLY (tests/p0-e2e): web 4310, API 5190. SYNTHETIC pictures only: the point where the page copies a video
// frame to its capture canvas is given a fictitious card or a cartoon face, so the application's own capture, upload and
// server checks run unchanged. It is not a camera test and shows nothing about accuracy or attack resistance.
//
// Start the stack with Liveness__Enabled=true, Liveness__BlinkExperimental=true and SessionExpiry__IdleTimeoutMinutes=2,
// give the administrator a staff reference and create an approver (staff commands), then:
//   cd tests/system && node full-journey.e2e.mjs
//   (EKYC_UI_URL, EKYC_API_URL, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD, EKYC_APPROVER_USER, EKYC_APPROVER_PASSWORD set)
// The last step stops the processing service of the disposable stack and does not start it again.
import { chromium } from 'playwright-core';
import { autoCaptured, watchUploads, stableCamera } from './auto-capture.mjs';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const BASE = process.env.EKYC_UI_URL;
const API = process.env.EKYC_API_URL;
assert.ok(BASE?.endsWith(':4310') && API?.endsWith(':5190'), 'run this against the disposable P0 stack only (tests/p0-e2e)');
const admin = [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
const approver = [process.env.EKYC_APPROVER_USER, process.env.EKYC_APPROVER_PASSWORD];
assert.ok([...admin, ...approver].every(Boolean), 'set the administrator and approver credentials');

const artifacts = join(here, 'artifacts', 'full-journey');
const samples = join(artifacts, 'samples');
mkdirSync(samples, { recursive: true });
const python = join(root, 'ai-engine', '.venv', 'Scripts', 'python.exe');
const made = spawnSync(python, ['-c', [
  'import sys; from pathlib import Path; from PIL import Image',
  'from tests.fixtures.synthetic_cards import card_bytes; from tests.fixtures.synthetic_faces import face_jpeg',
  'out = Path(sys.argv[1])',
  'for name, t, s in (("pan", "PAN", "FRONT"), ("aadhaar_front", "AADHAAR", "FRONT"), ("aadhaar_back", "AADHAAR", "BACK")):',
  '    (out / f"{name}.jpg").write_bytes(card_bytes(t, s))',
  'Image.new("RGB", (1000, 630), (120, 112, 104)).save(out / "blank.jpg")',
  '(out / "face_noface.jpg").write_bytes(face_jpeg(scale=0.01))',
  'for n, kw in (("centre", {}), ("closed", {"eyes_closed": True}), ("left", {"yaw": 1.1}), ("right", {"yaw": -1.2})):',
  '    (out / f"face_{n}.jpg").write_bytes(face_jpeg(scale=0.85, **kw))',
].join('\n'), samples], { cwd: join(root, 'ai-engine'), encoding: 'utf8' });
if (made.status !== 0) throw new Error(`sample generation failed: ${made.stderr}`);
const dataUrl = (name) => `data:image/jpeg;base64,${readFileSync(join(samples, `${name}.jpg`)).toString('base64')}`;
const FACES = ['face_centre', 'face_closed', 'face_left', 'face_right', 'face_noface'];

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

// ---- API (used only to set up the workflow and to read back what the browser did) ----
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

// ---- applicant page ----
async function newApplicant({ denyCamera = false } = {}) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1100 }, permissions: ['camera'] });
  await stableCamera(context, channel);
  if (denyCamera) {
    await context.addInitScript(() => {
      navigator.mediaDevices.getUserMedia = async () => { throw new DOMException('Permission denied', 'NotAllowedError'); };
    });
  }
  await context.addInitScript(() => {
    window.__subject = { mode: 'card', card: null, faces: {}, frames: 0, instruction: '', sinceInstruction: 0, seen: [], sentences: [] };
    const draw = CanvasRenderingContext2D.prototype.drawImage;
    function pose(s) {
      const text = document.querySelector('[data-testid="liveness-instruction"]')?.textContent?.trim() ?? '';
      if (text !== s.instruction) { s.instruction = text; s.sinceInstruction = 0; if (text) s.seen.push(text); }
      const said = document.querySelector('[data-testid="liveness-read-aloud"] strong')?.textContent?.trim();
      if (said && s.sentences.at(-1) !== said) s.sentences.push(said);
      const n = s.sinceInstruction++;
      if (s.mode === 'wrong') return s.faces.face_left;
      if (s.mode === 'still') return s.faces.face_centre;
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
      const dx = s.mode === 'card' ? 0 : (s.frames % 4) * 2; // a person is never perfectly still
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
  return page;
}
const id = (p, t) => p.locator(`[data-testid="${t}"]`);
async function loadFaces(page) {
  const faces = Object.fromEntries(FACES.map((n) => [n, dataUrl(n)]));
  await page.evaluate(async (urls) => {
    for (const [name, url] of Object.entries(urls)) { const img = new Image(); img.src = url; await img.decode(); window.__subject.faces[name] = img; }
  }, faces);
}
const showCard = (page, name) => page.evaluate(async (url) => {
  if (!url) { window.__subject.card = null; return; }
  const img = new Image(); img.src = url; await img.decode(); window.__subject.card = img; window.__subject.mode = 'card';
}, name ? dataUrl(name) : null);
const subject = (page, mode) => page.evaluate((m) => { window.__subject.mode = m; }, mode);
const station = (page, key) => page.getAttribute(`[data-testid="station-${key}"]`, 'data-status');
const waitText = (page, testId, re, timeout = 90000) => page.waitForFunction(
  ([i, src]) => new RegExp(src, 'i').test(document.querySelector(`[data-testid="${i}"]`)?.textContent ?? ''), [testId, re.source], { timeout });
const sessionOf = (page) => page.evaluate(() => JSON.parse(sessionStorage.getItem('ekyc.session')));

/** Chrome's fake capture device sometimes ends its own track. Only that is recovered from, through the screen's "Try again". */
let recoveries = 0;
async function recoverCamera(page, label) {
  const veil = page.locator('.veil-error');
  if (!(await veil.count())) return;
  const text = (await veil.innerText()).replace(/\s+/g, ' ');
  assert.match(text, /disconnected or stopped/i, `${label}: ${text}`);
  assert.ok(++recoveries <= 6, 'the fake camera dropped too often to trust this run');
  console.log(`    ! ${label}: the browser ended the camera track; "Try again" #${recoveries}`);
  await veil.locator('button', { hasText: 'Try again' }).click();
}
const captured = (page, label) => autoCaptured(page, label, { onCameraError: recoverCamera });
async function settle(page, label, milliseconds) {
  for (const until = Date.now() + milliseconds; Date.now() < until;) {
    await recoverCamera(page, label);
    await page.waitForTimeout(500);
  }
}
async function startApplicant(page) {
  await page.goto(BASE);
  await loadFaces(page);
  await id(page, 'start-capture').click();
  await id(page, 'auto-capture').waitFor({ state: 'visible', timeout: 30000 });
  await id(page, 'requirement-checklist').waitFor();
}
async function captureDocuments(page) {
  await showCard(page, 'pan');
  await captured(page, 'pan');
  await waitText(page, 'requirement-next', /aadhaar/);
  await showCard(page, 'aadhaar_front');
  await captured(page, 'aadhaar front');
  await waitText(page, 'requirement-next', /back/);
  await showCard(page, 'aadhaar_back');
  await captured(page, 'aadhaar back');
}
/** The applicant is told the outcome is for a person to decide, and never that they were approved or verified. */
async function assertPendingResult(page) {
  await id(page, 'result-panel').waitFor({ timeout: 120000 });
  const text = await id(page, 'result-panel').innerText();
  assert.match(text, /review/i);
  assert.doesNotMatch(text, /\b(APPROVED|REJECTED|LIVE_CONFIRMED)\b/);
  const claim = /.{0,80}(?<!no )identity (has been )?verified\b.{0,80}/i.exec(text.replace(/\s+/g, ' '));
  assert.ok(!claim, `the screen claims a verified identity: ${claim?.[0]}`);
  return text;
}

let originalDefault = null;
let firstCase = null;
let secondCase = null;
let exit = 0;
try {
  console.log(`E-KYC full journey against ${BASE} (${channel}), synthetic pictures only`);

  await step('Setup: publish a PAN + Aadhaar requirements workflow and make it the default for this run', async () => {
    const definitions = await call('GET', '/api/workflows/definitions');
    originalDefault = definitions.find((d) => d.isDefault)?.id;
    const code = `FULL_${Date.now()}`;
    const draft = await call('POST', '/api/workflows', { code, name: code, description: 'full journey browser test' });
    const need = (key, documentType, displayOrder, ...sides) => ({ key, name: key.replace('_ID', ' card'), documentType, isRequired: true,
      displayOrder, recaptureAllowed: true, maxAttempts: 3, sides: sides.map((s, i) => ({ sideKey: s, label: s === 'BACK' ? 'Back' : 'Front', sequence: i + 1, isRequired: true })) });
    await call('PUT', `/api/workflows/${draft.id}/requirements`, { requirements: [need('PAN_ID', 'PAN', 1, 'FRONT'), need('AADHAAR_ID', 'AADHAAR', 2, 'FRONT', 'BACK')] });
    const published = await call('POST', `/api/workflows/${draft.id}/publish`, { comment: null });
    await call('POST', `/api/workflows/definitions/${published.workflowDefinitionId}/default`);
  });

  const applicant = await newApplicant();
  await step('Applicant 1: session starts with the requirement list from the server', async () => {
    await startApplicant(applicant);
    assert.equal(await applicant.locator('[data-testid^="req-"][data-state]').count(), 2);
    await waitText(applicant, 'requirement-next', /pan/);
  });

  await step('Applicant 1: a picture without a document is not captured, and the screen says what it is waiting for', async () => {
    await showCard(applicant, 'blank');
    await settle(applicant, 'blank picture', 6000);
    await id(applicant, 'auto-status').waitFor();
    assert.equal(applicant.uploads, 0);
    const hint = (await id(applicant, 'auto-status').innerText()).replace(/\s+/g, ' ');
    console.log(`    screen says: ${hint}`);
    assert.ok(hint.length > 10);
  });

  await step('Applicant 1: a lost upload is reported and recaptured, without a duplicate document', async () => {
    let dropped = 0;
    await applicant.route(/\/sides\/FRONT\/capture$/, (route) => (dropped++ === 0 ? route.abort('connectionfailed') : route.continue()));
    await showCard(applicant, 'pan');
    const until = Date.now() + 90000;
    while (dropped === 0 && Date.now() < until) await applicant.waitForTimeout(200);
    assert.equal(dropped > 0, true, 'no upload was attempted');
    // Wait for the screen to say so before answering it; it may also carry on by itself.
    const veil = applicant.locator('.veil-error');
    for (const limit = Date.now() + 15000; Date.now() < limit && applicant.uploads === 0 && !(await veil.count());) await applicant.waitForTimeout(200);
    if (await veil.count()) {
      console.log(`    screen says: ${(await veil.innerText()).replace(/\s+/g, ' ')}`);
      assert.match(await veil.innerText(), /cannot be reached|not available|try again/i);
      await veil.locator('button', { hasText: 'Try again' }).click();
    }
    await captured(applicant, 'pan after the lost request');
    await applicant.unroute(/\/sides\/FRONT\/capture$/);
  });

  await step('Applicant 1: progress survives a page refresh', async () => {
    await waitText(applicant, 'requirement-next', /aadhaar/);
    await applicant.reload();
    await id(applicant, 'requirement-checklist').waitFor();
    await waitText(applicant, 'requirement-next', /aadhaar/);
    await loadFaces(applicant);
    await id(applicant, 'auto-capture').waitFor({ state: 'visible', timeout: 30000 });
  });

  let firstSentence;
  await step('Applicant 1: both Aadhaar sides, then a wrong movement captures nothing and offers another try', async () => {
    await showCard(applicant, 'aadhaar_front');
    applicant.taken = applicant.uploads;
    await captured(applicant, 'aadhaar front');
    await waitText(applicant, 'requirement-next', /back/);
    await showCard(applicant, 'aadhaar_back');
    await captured(applicant, 'aadhaar back');
    await subject(applicant, 'wrong');
    await id(applicant, 'liveness-read-aloud').waitFor({ timeout: 120000 });
    firstSentence = (await id(applicant, 'liveness-read-aloud').locator('strong').innerText()).trim();
    assert.match(await id(applicant, 'liveness-read-aloud').innerText(), /No sound is recorded or checked/);
    await applicant.screenshot({ path: join(artifacts, '01-challenge.png') });
    await id(applicant, 'liveness-retry').waitFor({ timeout: 90000 });
    assert.equal(await id(applicant, 'result-panel').count(), 0);
  });

  await step('Applicant 1: the new attempt has a new sentence and ends waiting for a person, not approved', async () => {
    await subject(applicant, 'cooperative');
    await id(applicant, 'liveness-retry').click();
    await assertPendingResult(applicant);
    const sentences = await applicant.evaluate(() => window.__subject.sentences);
    console.log(`    sentences shown: ${sentences.join(' | ')}`);
    assert.ok(new Set(sentences).size >= 2 && sentences[0] === firstSentence, 'the second attempt repeated the sentence');
    assert.equal(await station(applicant, 'DOCUMENT_VERIFICATION'), 'MANUAL_REVIEW'); // read, but nothing can establish it
    firstCase = (await sessionOf(applicant)).id;
    assert.deepEqual(applicant.errors, []);
    await applicant.screenshot({ path: join(artifacts, '02-result.png'), fullPage: true });
  });

  const second = await newApplicant();
  await step('Applicant 2: unable to do the movements, asks for a person; routed to review, not rejected', async () => {
    await startApplicant(second);
    await captureDocuments(second);
    await subject(second, 'still');
    await id(second, 'liveness-assist').waitFor({ timeout: 120000 });
    await id(second, 'liveness-assist').click();
    await assertPendingResult(second);
    secondCase = (await sessionOf(second)).id;
  });

  await step('A refused camera is explained and no document or result is created', async () => {
    const p = await newApplicant({ denyCamera: true });
    await p.goto(BASE);
    await id(p, 'start-capture').click();
    await p.locator('.veil-error').waitFor({ timeout: 30000 });
    const text = await p.locator('.veil-error').innerText();
    assert.match(text, /camera|permission/i);
    assert.equal(p.uploads, 0);
    await p.screenshot({ path: join(artifacts, '03-camera-refused.png') });
    await p.context().close();
  });

  // ---- reviewer and second approver ----
  const signIn = async ([user, password]) => {
    const page = await (await browser.newContext({ viewport: { width: 1440, height: 1400 } })).newPage();
    page.errors = [];
    page.on('pageerror', (e) => page.errors.push(e.message));
    await page.goto(`${BASE}/admin/login`);
    await page.fill('#userName', user);
    await page.fill('#password', password);
    await page.click('button[type="submit"]');
    await id(page, 'nav-reviews').waitFor();
    return page;
  };
  const citeAll = async (page) => {
    const boxes = id(page, 'review-evidence').locator('input[type="checkbox"]');
    await boxes.first().waitFor();
    for (let i = 0; i < (await boxes.count()); i++) await boxes.nth(i).check();
    return boxes.count();
  };

  await step('Operator: records a recommendation in the console and is offered no decision', async () => {
    const operator = await signIn(['operator', process.env.EKYC_OPERATOR_PASSWORD ?? admin[1]]);
    await operator.goto(`${BASE}/admin/sessions/${firstCase}`);
    await id(operator, 'review-recommend-only').waitFor();
    assert.equal(await id(operator, 'review-approve').count(), 0);
    assert.equal(await id(operator, 'review-reject').count(), 0);
    await id(operator, 'review-comment').fill('I examined the images and recommend that a reviewer looks at the document layout');
    await id(operator, 'review-recommend-approval').click();
    await operator.locator('li[data-action="RECOMMEND_APPROVAL"]').last().waitFor();
    const { caseState } = await call('GET', `/api/reviews/${firstCase}/decision`);
    assert.equal(caseState, 'AWAITING_REVIEW');
    await operator.context().close();
  });

  let reviewer;
  await step('Reviewer: sees each document, the comparison, the biometric checks, the values and why approval is blocked', async () => {
    reviewer = await signIn(admin);
    await reviewer.goto(`${BASE}/admin/sessions/${firstCase}`);
    await id(reviewer, 'assessments').waitFor();
    const text = (await id(reviewer, 'assessments').innerText()).toLowerCase();
    for (const heading of ['pan id', 'aadhaar id', 'agreement between documents', 'biometric checks', 'compared values', 'sentence read aloud'])
      assert.ok(text.includes(heading), `no section ${heading}`);
    await id(reviewer, 'review-blockers').waitFor();
    assert.equal(await id(reviewer, 'assessments').locator('.outcome[data-tone="good"]').count(), 0);
    assert.equal(await citeAll(reviewer), 4, 'three document pages and the selfie');
    await reviewer.screenshot({ path: join(artifacts, '04-reviewer.png'), fullPage: true });
  });

  await step('Reviewer: a comment repeating a value from the case is refused', async () => {
    await id(reviewer, 'review-comment').fill('SAMPLE PERSON matches the photograph on the card');
    await id(reviewer, 'review-add-comment').click();
    await reviewer.locator('.alert-danger', { hasText: /name, date of birth or address|invalid/i }).first().waitFor();
    const history = await call('GET', `/api/reviews/${firstCase}`);
    assert.deepEqual(history.map((h) => h.action), ['RECOMMEND_APPROVAL']); // the refused comment was not stored
  });

  await step('Reviewer: requests an exception and cannot approve it; the second approver approves it', async () => {
    await id(reviewer, 'review-comment').fill('No approved method can verify this case, so every current image was examined side by side');
    await id(reviewer, 'review-reason').selectOption('POLICY_EXCEPTION');
    await id(reviewer, 'review-approve').click();
    await id(reviewer, 'review-own-request').waitFor();
    assert.equal(await id(reviewer, 'review-approve-exception').count(), 0);
    const other = await signIn(approver);
    await other.goto(`${BASE}/admin/sessions/${firstCase}`);
    await id(other, 'review-second-approver').waitFor();
    await citeAll(other);
    await id(other, 'review-comment').fill('I examined the images independently and agree that the exception is justified');
    await id(other, 'review-approve-exception').click();
    await other.locator('li[data-action="APPROVE_EXCEPTION"]').last().waitFor();
    const { events, caseState } = await call('GET', `/api/reviews/${firstCase}/decision`);
    assert.equal(caseState, 'APPROVED');
    const decision = events.find((e) => e.eventType === 'DECISION');
    assert.notEqual(decision.actorId, decision.secondApproverId);
    assert.ok(events.some((e) => e.eventType === 'EXCEPTION_APPROVED' && /does not turn a check into a pass/.test(e.explanation)));
    await other.context().close();
  });

  await step('After the decision the images are removed; the assessments and audit entries remain', async () => {
    const before = (await call('GET', `/api/reviews/${firstCase}/assessments`)).items.length;
    const until = Date.now() + 150000;
    let kept;
    do {
      await reviewer.waitForTimeout(3000);
      kept = (await call('GET', `/api/admin/sessions/${firstCase}`)).evidence.filter((e) => !e.deletedAt).length;
    } while (kept > 0 && Date.now() < until);
    assert.equal(kept, 0, `${kept} images still held`);
    assert.equal((await call('GET', `/api/reviews/${firstCase}/assessments`)).items.length, before);
    assert.doesNotMatch(JSON.stringify(await call('GET', `/api/reviews/${firstCase}/assessments`)), /SAMPLE PERSON/);
    await reviewer.goto(`${BASE}/admin/sessions/${firstCase}`);
    await id(reviewer, 'assessments').waitFor();
    await reviewer.screenshot({ path: join(artifacts, '05-after-deletion.png'), fullPage: true });
  });

  await step('Reviewer: the undecided case is listed with its deletion date and can be extended with a reason', async () => {
    await reviewer.goto(`${BASE}/admin`);
    await id(reviewer, 'pending-originals').waitFor();
    const row = reviewer.locator(`[data-testid="pending-originals"] tr[data-session="${secondCase}"]`);
    await row.locator('[data-testid="pending-extend"]').click();
    await id(reviewer, 'pending-justification').fill('Waiting for a second examiner before this case is decided');
    await id(reviewer, 'pending-days').fill('20');
    await id(reviewer, 'pending-confirm').click();
    await row.locator('text=(extended)').waitFor();
  });

  await step('Reviewer: rejects the second case with a category and an explanation', async () => {
    await reviewer.goto(`${BASE}/admin/sessions/${secondCase}`);
    await citeAll(reviewer);
    await id(reviewer, 'review-comment').fill('The movement check was not performed and the images do not allow the holder to be confirmed');
    await id(reviewer, 'review-reason').selectOption('BIOMETRIC');
    await id(reviewer, 'review-reject').click();
    await reviewer.locator('li[data-action="REJECT"]').last().waitFor();
    assert.equal((await call('GET', `/api/reviews/${secondCase}/decision`)).caseState, 'REJECTED');
    assert.deepEqual(reviewer.errors, []);
  });

  await step('An abandoned session expires and is not resumed', async () => {
    const p = await newApplicant();
    await startApplicant(p);
    const { id: sessionId } = await sessionOf(p);
    await p.goto('about:blank');
    const until = Date.now() + 300000;
    let status;
    do {
      await new Promise((r) => setTimeout(r, 5000));
      status = (await call('GET', `/api/admin/sessions/${sessionId}`)).state.status;
    } while (status !== 'EXPIRED' && Date.now() < until);
    assert.equal(status, 'EXPIRED');
    await p.goto(BASE);
    await p.locator('[data-testid="session-expired"], [data-testid="start-capture"]').first().waitFor({ timeout: 30000 });
    console.log(`    applicant sees: ${(await id(p, 'session-expired').count()) ? 'session expired' : 'a fresh start'}`);
    await p.context().close();
  });

  await step('With the processing service stopped, nothing passes and no case is approved or rejected', async () => {
    const processing = readFileSync(join(root, 'tests', 'p0-e2e', '.state', 'pids.txt'), 'utf8').split(/\s+/).filter(Boolean)[0];
    assert.equal(spawnSync('taskkill.exe', ['/PID', processing, '/T', '/F']).status, 0, 'could not stop the processing service');
    const p = await newApplicant();
    await p.goto(BASE);
    await id(p, 'start-capture').click();
    await id(p, 'auto-capture').waitFor({ state: 'visible', timeout: 30000 });
    await showCard(p, 'pan');
    await settle(p, 'service stopped', 20000);
    const { id: sessionId } = await sessionOf(p);
    const screen = (await p.locator('body').innerText()).replace(/\s+/g, ' ');
    const detail = await call('GET', `/api/admin/sessions/${sessionId}`);
    console.log(`    uploads accepted: ${p.uploads}; session ${detail.state.status}, review ${detail.state.reviewStatus}`);
    assert.doesNotMatch(screen, /\b(APPROVED|REJECTED)\b/);
    assert.ok(!['APPROVED', 'REJECTED'].includes(detail.state.reviewStatus));
    assert.notEqual(detail.state.status, 'COMPLETED');
    await p.screenshot({ path: join(artifacts, '06-service-down.png') });
  });
} catch (e) {
  exit = 1;
  console.log('FAILED:', e.message.split('\n')[0]);
} finally {
  if (originalDefault) await call('POST', `/api/workflows/definitions/${originalDefault}/default`).catch((e) => console.log(e.message));
  writeFileSync(join(artifacts, 'results.json'), JSON.stringify(results, null, 2));
  await Promise.race([browser.close(), new Promise((r) => setTimeout(r, 15000))]);
  console.log(`${recoveries} fake-camera recoveries`);
  console.log(`${results.filter((r) => r.result === 'PASSED').length}/${results.length} steps passed`);
  process.exit(exit);
}
