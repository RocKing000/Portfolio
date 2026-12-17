// Independent second approval, end to end through the Angular console and the .NET API.
// DISPOSABLE STACK ONLY (tests/p0-e2e): web 4310, API 5190. Needs a synthetic case waiting for review
// (run tests/integration/test_p0_containment_live.py twice: two are needed), a staff reference on the administrator and an approver
// account, both made with the host command:
//   dotnet Kyc.API.dll staff set-person admin E2E-ADMIN
//   dotnet Kyc.API.dll staff create-approver e2e.approver E2E-APPROVER "E2E Approver"
//   cd tests/system && node second-approval.e2e.mjs
//   (EKYC_UI_URL, EKYC_API_URL, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD, EKYC_APPROVER_USER, EKYC_APPROVER_PASSWORD set)
import { chromium } from 'playwright-core';
import { existsSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const here = dirname(fileURLToPath(import.meta.url));
const BASE = process.env.EKYC_UI_URL;
const API = process.env.EKYC_API_URL;
assert.ok(BASE?.endsWith(':4310') && API?.endsWith(':5190'), 'run this against the disposable P0 stack only (tests/p0-e2e)');
const admin = [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
const approver = [process.env.EKYC_APPROVER_USER, process.env.EKYC_APPROVER_PASSWORD];
assert.ok([...admin, ...approver].every(Boolean), 'set the administrator and approver credentials');
const artifacts = join(here, 'artifacts');
mkdirSync(artifacts, { recursive: true });

const token = async ([userName, password]) => {
  const r = await fetch(`${API}/api/auth/login`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ userName, password }) });
  assert.equal(r.status, 200, `sign-in of ${userName}`);
  return { authorization: `Bearer ${(await r.json()).accessToken}` };
};
const get = async (auth, url) => (await fetch(`${API}${url}`, { headers: auth }));
const adminAuth = await token(admin);
const approverAuth = await token(approver);

// Two undecided synthetic cases that are not driving licences (an unread or expired licence can never be approved).
const queue = await (await get(adminAuth, '/api/reviews/queue?pageSize=100')).json();
const usable = queue.items.filter((i) => i.documentType !== 'DRIVING_LICENSE' && !i.awaitingSecondApproval);
assert.ok(usable.length >= 2, `need two cases waiting for review, found ${usable.length}`);
const [first, second] = usable;

const channel = process.env.EKYC_BROWSER ?? (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe') ? 'chrome' : 'msedge');
const browser = await chromium.launch({ channel, headless: !process.env.HEADED });
const step = (text) => console.log(`  ✔ ${text}`);
let code = 0;
try {
  const signIn = async ([user, password]) => {
    const page = await (await browser.newContext({ viewport: { width: 1440, height: 1400 } })).newPage();
    await page.goto(`${BASE}/admin/login`);
    await page.fill('#userName', user);
    await page.fill('#password', password);
    await page.click('button[type="submit"]');
    await page.locator('[data-testid="nav-reviews"]').waitFor();
    return page;
  };
  const id = (p, t) => p.locator(`[data-testid="${t}"]`);
  const fill = async (page, comment) => {
    const boxes = id(page, 'review-evidence').locator('input[type="checkbox"]');
    await boxes.first().waitFor();
    for (let i = 0; i < (await boxes.count()); i++) await boxes.nth(i).check();
    await id(page, 'review-comment').fill(comment);
  };
  const request = async (page, caseId) => {
    await page.goto(`${BASE}/admin/sessions/${caseId}`);
    await fill(page, 'No approved method can verify this case, so every current image was examined side by side');
    await id(page, 'review-reason').selectOption('POLICY_EXCEPTION');
    await id(page, 'review-approve').click();
    await id(page, 'review-pending-exception').waitFor();
  };

  const requester = await signIn(admin);
  await request(requester, first.sessionId);
  await id(requester, 'review-own-request').waitFor();
  assert.equal(await id(requester, 'review-approve-exception').count(), 0);
  step('requester: exception requested in the console; no approval is offered for their own request');

  const own = await fetch(`${API}/api/reviews/${first.sessionId}/actions`, {
    method: 'POST', headers: { ...adminAuth, 'content-type': 'application/json' },
    body: JSON.stringify({ action: 'APPROVE_EXCEPTION', comment: 'Trying to approve my own request directly' }),
  });
  assert.equal(own.status, 403);
  step(`requester: direct API approval refused (${own.status})`);

  const page = await signIn(approver);
  await page.waitForURL(/\/admin\/reviews/);
  assert.equal(await page.locator('a', { hasText: 'Dashboard' }).count(), 0);
  await id(page, 'awaiting-second').first().waitFor();
  assert.equal((await get(approverAuth, `/api/admin/sessions/${second.sessionId}`)).status, 403);
  assert.equal((await get(approverAuth, '/api/admin/audit-logs')).status, 403);
  step('approver: lands on the review queue, has no dashboard, and cannot read other cases or the audit log');

  await page.goto(`${BASE}/admin/sessions/${first.sessionId}`);
  await id(page, 'review-second-approver').waitFor();
  await id(page, 'review-blockers').waitFor();
  assert.equal(await id(page, 'review-reject').count(), 0);
  await page.screenshot({ path: join(artifacts, 'second-approval-pending.png'), fullPage: true });
  await fill(page, 'I examined the images independently and agree that the exception is justified');
  await id(page, 'review-approve-exception').click();
  await page.locator('li[data-action="APPROVE_EXCEPTION"]').last().waitFor();
  await page.locator('li[data-action="REQUEST_EXCEPTION"]').last().waitFor();
  await page.screenshot({ path: join(artifacts, 'second-approval-done.png'), fullPage: true });
  step('approver: approved in the console; both entries appear in the history');

  const events = (await (await get(adminAuth, `/api/reviews/${first.sessionId}/decision`)).json()).events;
  const requested = events.findLast((e) => e.eventType === 'EXCEPTION_REQUESTED'); // a reused stack may hold a refused one
  const decision = events.find((e) => e.eventType === 'DECISION');
  assert.equal(decision.resultingState, 'APPROVED');
  assert.equal(decision.exceptionId, requested.eventId);
  assert.notEqual(decision.actorId, decision.secondApproverId);
  step('API: the decision names both people and links to the request');

  await request(requester, second.sessionId);
  await page.goto(`${BASE}/admin/sessions/${second.sessionId}`);
  await id(page, 'review-refuse-exception').waitFor();
  await id(page, 'review-comment').fill('The explanation does not justify departing from the failed checks');
  await id(page, 'review-refuse-exception').click();
  await page.locator('li[data-action="REFUSE_EXCEPTION"]').last().waitFor();
  const after = await (await get(adminAuth, `/api/reviews/${second.sessionId}/decision`)).json();
  assert.equal(after.caseState, 'AWAITING_REVIEW');
  step('approver: refused a second request in the console; the case returned to review');
} catch (e) {
  console.log(`  ✘ ${e.message.split('\n').slice(0, 8).join('\n    ')}`);
  code = 1;
} finally {
  await browser.close();
  process.exit(code);
}
