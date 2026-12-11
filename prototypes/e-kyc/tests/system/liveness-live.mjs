// Phase 3 live-stack check and bounded measurement (no browser). Drives the real API + real Python service + real YuNet detector
// with SYNTHETIC images only (cartoon faces, fictitious cards). It proves plumbing and policy against the running stack;
// it is NOT evidence of detection accuracy on real faces and NOT evidence of presentation-attack detection.
//
//   node tests/system/liveness-live.mjs --samples <dir> --sessions 6 --out result.json
//
// Requires the stack to be started with Liveness__Enabled=true. No credentials are needed or printed.
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const args = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, all) => (v.startsWith('--') ? [...a, [v.slice(2), all[i + 1]]] : a), []));
const API = process.env.EKYC_API_URL ?? 'http://127.0.0.1:5080';
const dir = args.samples;
const n = Number(args.sessions ?? 6);
const img = (name) => readFileSync(join(dir, name));
const H = (token) => ({ 'X-KYC-Session-Token': token });

const pct = (v, p) => { const s = [...v].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.ceil(p * s.length) - 1)] : null; };
const stats = (v) => ({ n: v.length, avgMs: v.length ? Math.round(v.reduce((a, b) => a + b, 0) / v.length) : null, p50Ms: pct(v, .5), p95Ms: pct(v, .95), maxMs: v.length ? Math.max(...v) : null });

async function post(path, token, body, headers = {}) {
  const t0 = performance.now();
  const r = await fetch(`${API}${path}`, { method: 'POST', headers: { ...H(token), ...headers }, body });
  const ms = Math.round(performance.now() - t0);
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not json */ }
  return { status: r.status, ms, json, text };
}

async function toSelfie(token, id) {
  await post(`/api/kyc/sessions/${id}/start`, token, '{}', { 'Content-Type': 'application/json' });
  for (const [type, file] of [['DOCUMENT_FRONT', 'card_front.jpg'], ['DOCUMENT_BACK', 'card_back.jpg']]) {
    const f = new FormData(); f.append('captureType', type); f.append('file', new Blob([img(file)], { type: 'image/jpeg' }), file);
    const r = await post(`/api/kyc/sessions/${id}/capture`, token, f);
    if (r.status !== 200) throw new Error(`${type} capture failed: ${r.status} ${r.text.slice(0, 200)}`);
  }
}

function framesForm(names) {
  const f = new FormData();
  for (const name of names) f.append('frames', new Blob([img(name)], { type: 'image/jpeg' }), name);
  return f;
}

// Frames that satisfy a server-issued challenge: for each step, 3 frames of the matching pose.
function framesFor(steps) {
  const pose = { TURN_LEFT: 'face_left.jpg', TURN_RIGHT: 'face_right.jpg', CENTRE: 'face_centre.jpg' };
  const out = [];
  for (const s of steps) for (let i = 0; i < 2; i++) out.push(pose[s.step]);
  return out.slice(0, 8);
}

const results = { api: API, sessions: [], checks: {}, latency: {} };
const submitMs = [], issueMs = [];
const outcomes = {};

for (let i = 0; i < n; i++) {
  const created = await (await fetch(`${API}/api/kyc/sessions`, { method: 'POST' })).json();
  const id = created.session.id, token = created.accessToken;
  await toSelfie(token, id);

  // plain selfie upload must be refused while liveness is enabled
  const plain = new FormData(); plain.append('captureType', 'SELFIE'); plain.append('file', new Blob([img('face_centre.jpg')], { type: 'image/jpeg' }), 's.jpg');
  const plainRes = await post(`/api/kyc/sessions/${id}/capture`, token, plain);

  const ch = await post(`/api/kyc/sessions/${id}/liveness/challenge`, token, null);
  issueMs.push(ch.ms);
  const steps = ch.json.steps;
  const sub = await post(`/api/kyc/sessions/${id}/liveness/challenge/${ch.json.challengeId}/frames`, token, framesForm(framesFor(steps)));
  submitMs.push(sub.ms);
  const replay = await post(`/api/kyc/sessions/${id}/liveness/challenge/${ch.json.challengeId}/frames`, token, framesForm(framesFor(steps)));
  const outcome = sub.json?.liveness?.outcome ?? `HTTP_${sub.status}`;
  outcomes[outcome] = (outcomes[outcome] ?? 0) + 1;
  results.sessions.push({
    steps: steps.map((s) => s.step), plainSelfieStatus: plainRes.status, plainSelfieCode: plainRes.json?.code ?? null,
    submitStatus: sub.status, outcome, reasons: sub.json?.liveness?.reasonCodes, challengeCompleted: sub.json?.liveness?.challengeCompleted,
    identityMatched: sub.json?.liveness?.identityMatched, sessionStatus: sub.json?.session?.status, replayStatus: replay.status,
    submitMs: sub.ms,
  });
}

// retry path with a face-less picture, then exhaustion
{
  const created = await (await fetch(`${API}/api/kyc/sessions`, { method: 'POST' })).json();
  const id = created.session.id, token = created.accessToken;
  await toSelfie(token, id);
  const seen = [];
  for (let a = 0; a < 3; a++) {
    const ch = await post(`/api/kyc/sessions/${id}/liveness/challenge`, token, null);
    const sub = await post(`/api/kyc/sessions/${id}/liveness/challenge/${ch.json.challengeId}/frames`, token, framesForm(Array(6).fill('face_noface.jpg')));
    seen.push({ attempt: ch.json.attemptNumber, outcome: sub.json?.liveness?.outcome, reasons: sub.json?.liveness?.reasonCodes, canRetry: sub.json?.liveness?.canRetry, session: sub.json?.session?.status });
  }
  const fourth = await post(`/api/kyc/sessions/${id}/liveness/challenge`, token, null);
  results.checks.noFaceRetries = { attempts: seen, fourthChallengeStatus: fourth.status };
}

results.latency = { issue: stats(issueMs), submit: stats(submitMs) };
results.checks.outcomes = outcomes;
const out = args.out ?? 'liveness-live-result.json';
writeFileSync(out, JSON.stringify(results, null, 2));
console.log(JSON.stringify({ outcomes, latency: results.latency, noFace: results.checks.noFaceRetries }, null, 1));
