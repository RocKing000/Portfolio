// Face-match browser journey: the real Angular UI + real API + real Python service + real YuNet detector + real OCR, in Chrome
// with Chrome's fake camera device. The picture the capture canvas receives is replaced by SYNTHETIC images (a fictitious
// passport data page with a cartoon portrait, a cartoon selfie). It proves UI / API / portrait-location plumbing, the
// applicant wording and the reviewer view. No face comparison happens (no embedding model exists), so every case ends in
// manual review. It is NOT evidence that portrait extraction or face matching works on real documents or real people.
//
// The stack must be running with FaceMatch__Enabled=true (the shipped default) and Liveness__Enabled=false (single automatic selfie;
// the automated check has its own browser test).
//   node tests/system/facematch-browser.e2e.mjs
// Environment: EKYC_UI_URL, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD.
import { chromium } from 'playwright-core';
import { autoCaptured, waitStatus, watchUploads, stableCamera, describeScreens } from './auto-capture.mjs';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const BASE = process.env.EKYC_UI_URL ?? 'http://localhost:4200';
const artifacts = join(here, 'artifacts', 'facematch');
mkdirSync(artifacts, { recursive: true });
const ADMIN = process.env.EKYC_ADMIN_USER;
const PASSWORD = process.env.EKYC_ADMIN_PASSWORD;
if (!ADMIN || !PASSWORD) throw new Error('Set EKYC_ADMIN_USER and EKYC_ADMIN_PASSWORD');

const python = join(root, 'ai-engine', '.venv', 'Scripts', 'python.exe');
const gen = spawnSync(python, [join(root, 'ai-engine', 'scripts', 'make_facematch_samples.py'), join(artifacts, 'samples')], { cwd: join(root, 'ai-engine'), encoding: 'utf8' });
if (gen.status !== 0) throw new Error(`sample generation failed: ${gen.stderr}`);
const dataUrl = (name) => `data:image/jpeg;base64,${readFileSync(join(artifacts, 'samples', `${name}.jpg`)).toString('base64')}`;

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({ channel, headless: !process.env.HEADED, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'] });
const results = [];
async function step(name, fn) {
  const t = Date.now();
  try { await fn(); results.push({ name, ok: true }); console.log(`  ✔ ${name} (${Date.now() - t} ms)`); }
  catch (e) { results.push({ name, ok: false, error: e.message }); console.log(`  ✘ ${name}\n    ${e.message.split('\n').slice(0, 8).join('\n    ')}`); await describeScreens(browser);
    throw e; }
}

async function newPage() {
  const context = await browser.newContext({ viewport: { width: 1440, height: 960 }, permissions: ['camera'] });
  await stableCamera(context, channel);
  await context.addInitScript(() => {
    const draw = CanvasRenderingContext2D.prototype.drawImage;
    CanvasRenderingContext2D.prototype.drawImage = function (...args) {
      draw.apply(this, args);
      const img = window.__ekycFakeFrame;
      if (img && args[0] instanceof HTMLVideoElement) {
        const { width: w, height: h } = this.canvas;
        const k = Math.min(w / img.naturalWidth, h / img.naturalHeight);
        this.fillStyle = '#6b6259'; this.fillRect(0, 0, w, h);
        draw.call(this, img, (w - img.naturalWidth * k) / 2, (h - img.naturalHeight * k) / 2, img.naturalWidth * k, img.naturalHeight * k);
      }
    };
  });
  const page = await context.newPage();
  watchUploads(page);
  page.prepares = [];
  page.on('response', (r) => { if (r.url().endsWith('/face-match/prepare')) page.prepares.push(r.status()); });
  page.on('pageerror', (e) => console.log('    [page error]', e.message));
  return page;
}

async function setFrame(page, name) {
  await page.evaluate(async (url) => {
    const img = new Image(); img.src = url; await img.decode(); window.__ekycFakeFrame = img;
  }, dataUrl(name));
}

const waitForCamera = (page) => page.locator('[data-testid="auto-capture"]').waitFor({ state: 'visible', timeout: 25000 });

let cameraFlakeRetries = 0;
/** Runs the journey in a fresh browser context. Chrome's fake camera occasionally reports "disconnected" at start-up (a known
 *  intermittent in this test environment); that, and only that, is retried once with a new context and counted in the output. */
async function journey(front, selfie) {
  for (let attempt = 1; ; attempt++) {
    const page = await newPage();
    try { await capture(page, front, selfie); return page; } catch (e) {
      const text = await page.locator('body').innerText().catch(() => '');
      await page.screenshot({ path: join(artifacts, 'debug.png') }).catch(() => {});
      await page.context().close();
      if (attempt === 1 && /camera was disconnected/i.test(text)) { cameraFlakeRetries++; console.log('    (fake camera reported "disconnected"; retrying once in a fresh context)'); continue; }
      console.log('    page text:', text.replace(/\s+/g, ' ').slice(0, 600));
      throw e;
    }
  }
}

async function capture(page, front, selfie) {
  await page.goto(BASE);
  await page.click('[data-testid="start-capture"]');
  await waitForCamera(page);
  await setFrame(page, front); await autoCaptured(page, 'front');
  await page.locator('.chip-tag', { hasText: 'BACK SIDE' }).waitFor({ timeout: 30000 });
  await setFrame(page, 'passport_back'); await autoCaptured(page, 'back');
  await page.waitForFunction(() => document.querySelector('[data-testid="station-SELFIE_CAPTURE"]')?.getAttribute('data-status') === 'ACTIVE', null, { timeout: 120000 });
  await setFrame(page, selfie);
  if (selfie === 'selfie_noface') return;
  await autoCaptured(page, 'selfie');
  await page.locator('[data-testid="result-panel"]').waitFor({ timeout: 90000 });
}

/** The applicant side: manual review, the given headline, no number anywhere near the face match. Returns the reference. */
async function applicantSees(page, headline) {
  const shown = await page.locator('[data-testid="face-match-headline"]').innerText();
  assert.match(shown, headline);
  const metric = await page.locator('.bio .metric').nth(0).innerText();
  assert.doesNotMatch(metric, /\d+(\.\d+)?\s*%|threshold|similarity|score/i);
  assert.doesNotMatch(await page.locator('[data-testid="result-panel"]').innerText(), /\bREJECTED\b|NO_MATCH/);
  const reference = (await page.locator('body').innerText()).match(/KYC-\d{8}-[A-Z0-9]{6}/)?.[0];
  assert.ok(reference, 'no session reference on the result screen');
  return reference;
}

let admin;
async function openAsReviewer(reference) {
  if (!admin) {
    admin = await newPage();
    await admin.goto(`${BASE}/admin/login`);
    await admin.fill('#userName', ADMIN);
    await admin.fill('#password', PASSWORD);
    await admin.click('button[type="submit"]');
    await admin.locator('h1', { hasText: 'Dashboard' }).waitFor();
  }
  await admin.goto(`${BASE}/admin/sessions`);
  await admin.fill('input[name="search"]', reference);
  await admin.keyboard.press('Enter');
  await admin.locator('[data-testid="session-row"]', { hasText: reference }).click();
  const card = admin.locator('[data-testid="biometric-review"]');
  await card.waitFor();
  assert.equal(await card.locator('input, textarea, select, button').count(), 0, 'nothing in the card can be edited');
  assert.doesNotMatch(await card.innerText(), /\d+\.\d+|%|spoof|similarity/i);
  return card.locator('[data-testid="face-comparisons"] tbody tr');
}

let exit = 0;
try {
  console.log(`E-KYC face-match browser test against ${BASE} (${channel})`);

  let reference;
  await step('Passport with a portrait: portraits are prepared during the selfie step; applicant sees "unable to compare", no score', async () => {
    const page = await journey('passport_front', 'selfie');
    reference = await applicantSees(page, /Unable to compare automatically/);
    assert.deepEqual(page.prepares, [204]);
    await page.screenshot({ path: join(artifacts, '01-applicant-unable-to-compare.png'), fullPage: true });
    await page.context().close();
  });

  await step('Reviewer sees the document comparison status without a score, and an ordinary approval is refused and a real rejection needs an explanation', async () => {
    const rows = await openAsReviewer(reference);
    assert.equal(await rows.count(), 1);
    assert.match(await rows.first().innerText(), /Not compared \(no approved matching model\)/);
    await admin.screenshot({ path: join(artifacts, '02-reviewer-biometrics.png'), fullPage: true });
    // D4: nothing here has passed, so an ordinary approval is refused; the decision is a proper rejection.
    await admin.click('[data-testid="review-approve"]');
    assert.equal(await admin.locator('[data-testid="review-history"] li[data-action]').count(), 0, 'a comment is required');
    await admin.selectOption('[data-testid="review-reason"]', 'BIOMETRIC');
    for (const box of await admin.locator('[data-testid="review-evidence"] input[type=checkbox]').all()) await box.check();
    await admin.fill('[data-testid="review-comment"]', 'No approved matching model exists, so the photographs could not be compared (synthetic test).');
    await admin.click('[data-testid="review-reject"]');
    await admin.locator('[data-testid="review-history"] li[data-action="REJECT"]').waitFor();
  });

  await step('Passport without a portrait: manual review, and the reviewer is told no portrait was found', async () => {
    const page = await journey('passport_front_noportrait', 'selfie');
    const ref = await applicantSees(page, /Manual review required/);
    await page.context().close();
    const rows = await openAsReviewer(ref);
    assert.match(await rows.first().innerText(), /No usable portrait found/);
  });

  await step('Selfie without a face: nothing is captured and the applicant is told why', async () => {
    const page = await journey('passport_front', 'selfie_noface');
    await waitStatus(page, /No face found/);
    await page.waitForTimeout(2000);
    assert.equal(page.uploads, 2, 'only the two document pages were uploaded');
    assert.equal(await page.locator('[data-testid="result-panel"]').count(), 0);
    await page.screenshot({ path: join(artifacts, '03-no-face.png') });
    await page.context().close();
  });
} catch (e) {
  exit = 1;
  console.log('FAILED:', e.message);
} finally {
  await browser.close();
  console.log(`${results.filter((r) => r.ok).length}/${results.length} steps passed (camera start-up retries: ${cameraFlakeRetries})`);
  process.exit(exit);
}
