// Phase 2.6 live-stack check and bounded measurement (no browser). Drives the real API with SYNTHETIC cards only
// (fictitious data from ai-engine/tests/fixtures), times each applicant request, then reads the shadow comparison results
// from the admin API. Nothing is retained: samples live in a scratch folder the caller deletes afterwards.
//
//   node tests/system/shadow-quality-live.mjs --samples <dir> --sessions 12 --label shadow-on --out result.json
//
// Credentials come from EKYC_ADMIN_USER / EKYC_ADMIN_PASSWORD or .local/dev-credentials.txt and are never printed.
import { readFileSync, writeFileSync, existsSync, readdirSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const args = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, all) => (v.startsWith('--') ? [...a, [v.slice(2), all[i + 1]]] : a), []));
const API = process.env.EKYC_API_URL ?? 'http://127.0.0.1:5080';
const samples = args.samples;
const count = Number(args.sessions ?? 12);
const label = args.label ?? 'run';
const waitForShadow = (args.wait ?? 'true') === 'true';

function adminCredentials() {
  if (process.env.EKYC_ADMIN_USER && process.env.EKYC_ADMIN_PASSWORD) return [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
  const file = join(root, '.local', 'dev-credentials.txt');
  const matches = existsSync(file) ? [...readFileSync(file, 'utf8').matchAll(/^(\S+) \/ (\S+)\s+\(role: Administrator\)/gm)] : [];
  const m = matches.at(-1);
  if (!m) throw new Error('Admin credentials not found');
  return [m[1], m[2]];
}

const pct = (v, p) => { const s = [...v].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.ceil(p * s.length) - 1)] : null; };
const stats = (v) => ({ n: v.length, avgMs: v.length ? Math.round(v.reduce((a, b) => a + b, 0) / v.length) : null, p50Ms: pct(v, .5), p95Ms: pct(v, .95), maxMs: v.length ? Math.max(...v) : null });

async function capture(id, token, type, bytes) {
  const form = new FormData();
  form.append('captureType', type);
  form.append('file', new Blob([bytes], { type: 'image/jpeg' }), 'capture.jpg');
  const t0 = performance.now();
  const r = await fetch(`${API}/api/kyc/sessions/${id}/capture`, { method: 'POST', headers: { 'X-KYC-Session-Token': token }, body: form });
  const ms = Math.round(performance.now() - t0);
  return { ms, status: r.status, state: r.ok ? await r.json() : null };
}

const pairs = readdirSync(samples).filter((f) => f.endsWith('_front.jpg')).map((f) => f.split('_')[0]).sort();
const selfie = readFileSync(join(samples, 'selfie.jpg'));
const sessions = [];
const wallStart = performance.now();
for (let i = 0; i < count; i++) {
  const p = pairs[i % pairs.length];
  const created = await (await fetch(`${API}/api/kyc/sessions`, { method: 'POST' })).json();
  const id = created.session.id, token = created.accessToken;
  await fetch(`${API}/api/kyc/sessions/${id}/start`, { method: 'POST', headers: { 'X-KYC-Session-Token': token, 'Content-Type': 'application/json' }, body: '{}' });
  const front = await capture(id, token, 'DOCUMENT_FRONT', readFileSync(join(samples, `${p}_front.jpg`)));
  const back = await capture(id, token, 'DOCUMENT_BACK', readFileSync(join(samples, `${p}_back.jpg`)));
  const self = await capture(id, token, 'SELFIE', selfie);
  const last = self.state ?? back.state ?? front.state;
  sessions.push({ id, sample: p, frontMs: front.ms, backMs: back.ms, selfieMs: self.ms, totalMs: front.ms + back.ms + self.ms,
    httpStatuses: [front.status, back.status, self.status],
    final: last ? { status: last.status, outcome: last.outcome, station: last.currentStation, manualReview: last.manualReviewRequired, message: last.statusMessage } : null });
}
const journeyWallMs = Math.round(performance.now() - wallStart);

const out = {
  label, measuredAt: new Date().toISOString(), sessions: sessions.length, journeyWallMs,
  frontCaptureMs: stats(sessions.map((s) => s.frontMs)), backCaptureMs: stats(sessions.map((s) => s.backMs)),
  selfieCaptureMs: stats(sessions.map((s) => s.selfieMs)), journeyMs: stats(sessions.map((s) => s.totalMs)),
  finalStates: Object.entries(sessions.reduce((a, s) => { const k = s.final ? `${s.final.status}/${s.final.outcome}` : 'none'; a[k] = (a[k] ?? 0) + 1; return a; }, {})),
};

if (waitForShadow) {
  const [user, password] = adminCredentials();
  const login = await (await fetch(`${API}/api/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ userName: user, password }) })).json();
  const auth = { Authorization: `Bearer ${login.accessToken}` };
  const ids = new Set(sessions.map((s) => s.id));
  let comparisons = [];
  const deadline = Date.now() + 120_000;
  while (Date.now() < deadline) {
    comparisons = [];
    for (let page = 1; ; page++) {
      const r = await (await fetch(`${API}/api/admin/shadow-quality/comparisons?page=${page}&pageSize=100`, { headers: auth })).json();
      comparisons.push(...r.items.filter((c) => ids.has(c.sessionId)));
      if (page * 100 >= r.total) break;
    }
    if (comparisons.length >= (args.expect ? Number(args.expect) : 0) && comparisons.every((c) => c.status !== 'PENDING') && comparisons.length > 0) break;
    if (args.expect === '0') break;
    await new Promise((r) => setTimeout(r, 500));
  }
  const summary = await (await fetch(`${API}/api/admin/shadow-quality/summary`, { headers: auth })).json();
  const byStatus = comparisons.reduce((a, c) => { a[c.status] = (a[c.status] ?? 0) + 1; return a; }, {});
  out.shadow = {
    comparisons: comparisons.length, byStatus,
    fieldDifferences: comparisons.filter((c) => c.differences.length).map((c) => ({ sample: sessions.find((s) => s.id === c.sessionId)?.sample, differences: c.differences })),
    hashesEqual: comparisons.every((c) => c.shadow && c.shadow.evidenceSha256 === c.evidenceSha256),
    baselineMs: stats(comparisons.map((c) => c.baselineDurationMs)),
    shadowMs: stats(comparisons.filter((c) => c.shadowDurationMs != null).map((c) => c.shadowDurationMs)),
    queueDelayMs: stats(comparisons.filter((c) => c.queueDelayMs != null).map((c) => c.queueDelayMs)),
    timeToComparisonMs: stats(comparisons.filter((c) => c.comparedAt).map((c) => Date.parse(c.comparedAt) - Date.parse(c.createdAt))),
    queueDepthAtEnd: summary.queueDepth, processCounters: summary.processCounters, tasksByStatus: summary.tasksByStatus,
  };
}
if (args.out) writeFileSync(args.out, JSON.stringify(out, null, 2));
console.log(JSON.stringify(out, null, 2));
