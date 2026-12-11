// Phase 4 live-stack check and bounded measurement (no browser). Drives the real API + real Python service + real YuNet detector
// + real OCR with SYNTHETIC images only (cartoon faces, fictitious passport pages). It proves plumbing and policy against the
// running stack; it is NOT evidence of portrait-extraction accuracy on real passports and NO face comparison is performed
// (no embedding model exists), so the best possible outcome is INCONCLUSIVE / MODEL_UNAVAILABLE.
//
//   node tests/system/facematch-live.mjs --samples <dir> --sessions 4 --out result.json
//
// Requires the stack to be started with FaceMatch__Enabled=true. No credentials are needed or printed.
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const args = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, all) => (v.startsWith('--') ? [...a, [v.slice(2), all[i + 1]]] : a), []));
const API = process.env.EKYC_API_URL ?? 'http://127.0.0.1:5080';
const dir = args.samples;
const n = Number(args.sessions ?? 4);
const img = (name) => readFileSync(join(dir, name));
const H = (token) => ({ 'X-KYC-Session-Token': token });
const pct = (v, p) => { const s = [...v].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.ceil(p * s.length) - 1)] : null; };
const stats = (v) => ({ n: v.length, avgMs: v.length ? Math.round(v.reduce((a, b) => a + b, 0) / v.length) : null, p50Ms: pct(v, .5), p95Ms: pct(v, .95), maxMs: v.length ? Math.max(...v) : null });

async function call(method, path, token, body, headers = {}) {
  const t0 = performance.now();
  const r = await fetch(`${API}${path}`, { method, headers: { ...H(token), ...headers }, body });
  const ms = Math.round(performance.now() - t0);
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not json */ }
  return { status: r.status, ms, json, text };
}

function upload(token, id, type, file) {
  const f = new FormData(); f.append('captureType', type); f.append('file', new Blob([img(file)], { type: 'image/jpeg' }), file);
  return call('POST', `/api/kyc/sessions/${id}/capture`, token, f);
}

async function journey({ front, back = 'passport_back.jpg', selfie }) {
  const created = await (await fetch(`${API}/api/kyc/sessions`, { method: 'POST' })).json();
  const id = created.session.id, token = created.accessToken;
  await call('POST', `/api/kyc/sessions/${id}/start`, token, '{}', { 'Content-Type': 'application/json' });
  const a = await upload(token, id, 'DOCUMENT_FRONT', front);
  const b = await upload(token, id, 'DOCUMENT_BACK', back);
  const s = await upload(token, id, 'SELFIE', selfie);
  const result = await call('GET', `/api/kyc/sessions/${id}/result`, token);
  const events = await call('GET', `/api/kyc/sessions/${id}/events`, token);
  const outcomeEvent = [...(events.json ?? [])].reverse().find((e) => e.eventType === 'FACE_MATCH_OUTCOME')?.data ?? null;
  return { id, token, captureMs: { front: a.ms, back: b.ms, selfie: s.ms }, selfieStatus: s.status, session: s.json, outcomeEvent, result: result.json, resultText: result.text, events: events.json ?? [], eventsText: events.text };
}

const out = { api: API, note: 'synthetic images; no comparison performed', checks: {}, latency: {} };
const selfieMs = [];

// 1. Happy path: a cartoon portrait inside the photo region, a clean selfie -> INCONCLUSIVE / MODEL_UNAVAILABLE -> manual review.
const happy = [];
for (let i = 0; i < n; i++) {
  const j = await journey({ front: 'passport_front.jpg', selfie: 'selfie.jpg' });
  selfieMs.push(j.captureMs.selfie);
  const fm = j.result?.faceMatch;
  happy.push({ docType: j.result?.documentType, outcome: fm?.outcomeCode, reasons: fm?.reasonCodes, score: fm?.score, recapture: fm?.recaptureTarget, status: j.session?.status,
    reads: j.events.filter((e) => e.eventType === 'FACE_MATCH_EVIDENCE_READ').length, selfieMs: j.captureMs.selfie });
  out.checks.noLeak = !/embedding|landmark|similarity/i.test(j.resultText + j.eventsText);
}
out.checks.happyPath = happy;

// 2. No portrait on the data page -> PORTRAIT_NOT_FOUND with a passport recapture hint (never the whole page).
{
  const j = await journey({ front: 'passport_front_noportrait.jpg', selfie: 'selfie.jpg' });
  const fm = j.result?.faceMatch;
  out.checks.noPortrait = { docType: j.result?.documentType, outcome: fm?.outcomeCode, reasons: fm?.reasonCodes, recapture: fm?.recaptureTarget, session: j.session?.status };
}

// 3. Selfie without a face -> FACE_NOT_FOUND with a selfie recapture hint.
{
  const j = await journey({ front: 'passport_front.jpg', selfie: 'selfie_noface.jpg' });
  const fm = j.result?.faceMatch;
  out.checks.noFaceSelfie = { outcome: j.outcomeEvent?.outcome ?? fm?.outcomeCode, reasons: j.outcomeEvent?.reasons ?? fm?.reasonCodes, recapture: j.outcomeEvent?.recapture ?? fm?.recaptureTarget, session: j.session?.status, resultHttpBody: fm ? 'present' : 'none (session still in progress)' };
}

out.latency.selfieStationIncludingFaceMatch = stats(selfieMs);
const file = args.out ?? 'facematch-live-result.json';
writeFileSync(file, JSON.stringify(out, null, 2));
console.log(JSON.stringify({ happy: happy.map((h) => [h.docType, h.outcome, h.reasons, h.status]), noPortrait: out.checks.noPortrait, noFaceSelfie: out.checks.noFaceSelfie, noLeak: out.checks.noLeak, latency: out.latency }, null, 1));
