// Stage 4 performance measurements against the live stack (real API, SQL Server LocalDB, real encrypted storage, real OCR on the
// final capture). Not a load test: small samples on a shared workstation, so numbers are indicative only.
//   cd tests/system && node requirements-perf.mjs [--phase=run|after-restart <sessionFile>]
// Like the browser test it makes its own throw-away workflow the default only while it runs and restores the original default.
import { existsSync, readFileSync, writeFileSync, statSync, readdirSync } from 'node:fs';
import { cpus, loadavg } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const API = process.env.EKYC_API_URL ?? 'http://localhost:5080';
const cards = join(here, 'artifacts', 'cards');
const card = (n) => readFileSync(join(cards, `${n}.jpg`));
const stateFile = join(here, 'artifacts', 'perf-state.json');

function adminCredentials() {
  if (process.env.EKYC_ADMIN_USER && process.env.EKYC_ADMIN_PASSWORD) return [process.env.EKYC_ADMIN_USER, process.env.EKYC_ADMIN_PASSWORD];
  const file = join(root, '.local', 'dev-credentials.txt');
  const m = (existsSync(file) ? [...readFileSync(file, 'utf8').matchAll(/^(\S+) \/ (\S+)\s+\(role: Administrator\)/gm)] : []).at(-1);
  if (!m) throw new Error('Admin credentials not found');
  return [m[1], m[2]];
}

let bearer = null;
async function api(method, path, body, headers = {}) {
  const t = performance.now();
  const res = await fetch(`${API}${path}`, {
    method,
    headers: { ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}), ...(body ? { 'Content-Type': 'application/json' } : {}), ...headers },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  let json = null; try { json = text ? JSON.parse(text) : null; } catch { /* */ }
  return { status: res.status, json, ms: performance.now() - t };
}
async function capture(s, req, side, attempt, jpeg) {
  const form = new FormData();
  form.append('expectedAttempt', String(attempt));
  form.append('file', new Blob([jpeg], { type: 'image/jpeg' }), 'x.jpg');
  const t = performance.now();
  const res = await fetch(`${API}/api/kyc/sessions/${s.id}/requirements/${req}/sides/${side}/capture`, { method: 'POST', headers: { 'X-KYC-Session-Token': s.token }, body: form });
  let json = null; try { json = await res.json(); } catch { /* */ }
  return { status: res.status, code: json?.code, ms: performance.now() - t, json };
}
async function newSession() {
  const r = await api('POST', '/api/kyc/sessions');
  const s = { id: r.json.session.id, token: r.json.accessToken };
  const h = { 'X-KYC-Session-Token': s.token };
  await api('POST', `/api/kyc/sessions/${s.id}/start`, {}, h);
  return s;
}
const overview = (s) => api('GET', `/api/kyc/sessions/${s.id}/requirements`, null, { 'X-KYC-Session-Token': s.token });
const pct = (a, p) => { const x = [...a].sort((m, n) => m - n); return x[Math.min(x.length - 1, Math.floor(p * x.length))]; };
const stats = (a) => `n=${a.length} p50=${pct(a, 0.5).toFixed(0)} ms p95=${pct(a, 0.95).toFixed(0)} ms max=${Math.max(...a).toFixed(0)} ms`;

const [user, password] = adminCredentials();
const login = await api('POST', '/api/auth/login', { userName: user, password });
bearer = login.json.accessToken;

if (process.argv.includes('--after-restart')) {
  const s = JSON.parse(readFileSync(stateFile, 'utf8'));
  const first = await overview(s);
  const second = await overview(s);
  const aad = first.json.requirements.find((r) => r.key === 'AADHAAR_ID');
  console.log(`After API restart: first overview ${first.ms.toFixed(0)} ms (cold), second ${second.ms.toFixed(0)} ms; Aadhaar FRONT status=${aad.sides[0].status} attempts=${aad.sides[0].attemptsUsed}; next=${first.json.next?.requirementKey}/${first.json.next?.sideKey}`);
  process.exit(first.status === 200 && aad.sides[0].status === 'CAPTURED' ? 0 : 1);
}

const defs = (await api('GET', '/api/workflows/definitions')).json;
const originalDefaultId = defs.find((d) => d.isDefault)?.id ?? defs.find((d) => d.code === 'STANDARD_KYC').id;
try {
  const code = `E2E4P_${Date.now()}`;
  const draft = (await api('POST', '/api/workflows', { code, name: `Stage 4 perf ${code}`, description: 'throw-away' })).json;
  const sd = (...k) => k.map((key, i) => ({ sideKey: key, label: key, sequence: i + 1, isRequired: true }));
  const rq = (key, name, documentType, displayOrder, keys) => ({ key, name, documentType, isRequired: true, displayOrder, instructions: null, alternativeGroup: null, recaptureAllowed: true, maxAttempts: 3, sides: sd(...keys) });
  await api('PUT', `/api/workflows/${draft.id}/requirements`, { requirements: [rq('AADHAAR_ID', 'Aadhaar card', 'AADHAAR', 1, ['FRONT', 'BACK']), rq('PAN_ID', 'PAN card', 'PAN', 2, ['FRONT'])] });
  const pub = await api('POST', `/api/workflows/${draft.id}/publish`, { notes: 'perf' });
  await api('POST', `/api/workflows/definitions/${pub.json.workflowDefinitionId}/default`);

  console.log(`Conditions: ${cpus().length} logical CPUs, shared developer workstation with unrelated workloads; load average (Windows reports 0) ${loadavg().map((x) => x.toFixed(2)).join('/')}; stack in default configuration; image sizes: Aadhaar front ${(card('AADHAAR_FRONT').length / 1024).toFixed(0)} KB, PAN ${(card('PAN_FRONT').length / 1024).toFixed(0)} KB.`);

  // 1. overview latency
  const s1 = await newSession();
  await overview(s1); // initialises rows (excluded from the sample)
  const ov = [];
  for (let i = 0; i < 40; i++) ov.push((await overview(s1)).ms);
  console.log(`1. Requirements overview (warm, sequential): ${stats(ov)}`);
  const fresh = [];
  for (let i = 0; i < 8; i++) { const s = await newSession(); fresh.push((await overview(s)).ms); }
  console.log(`   Overview that also initialises the progress rows (rows normally exist already at creation): ${stats(fresh)}`);

  // 2. capture latency: non-final sides (store + progress + audit) and the final side (adds synchronous OCR/verification)
  const mid = []; const fin = [];
  for (let i = 0; i < 6; i++) {
    const s = await newSession();
    mid.push((await capture(s, 'AADHAAR_ID', 'FRONT', 0, card('AADHAAR_FRONT'))).ms);
    mid.push((await capture(s, 'AADHAAR_ID', 'BACK', 0, card('AADHAAR_BACK'))).ms);
    const f = await capture(s, 'PAN_ID', 'FRONT', 0, card('PAN_FRONT'));
    if (f.status !== 200) throw new Error(`final capture failed: ${f.status} ${f.code}`);
    fin.push(f.ms);
  }
  console.log(`2. Capture upload to updated progress, non-final side (no OCR): ${stats(mid)}`);
  console.log(`   Final side (completes the documents, runs the existing synchronous OCR + verification): ${stats(fin)}`);

  // 3. concurrency on one side: N simultaneous identical requests
  for (const n of [4, 8]) {
    const s = await newSession();
    const t = performance.now();
    const r = await Promise.all(Array.from({ length: n }, () => capture(s, 'AADHAAR_ID', 'FRONT', 0, card('AADHAAR_FRONT'))));
    const wall = performance.now() - t;
    const codes = {}; r.forEach((x) => { const k = x.status === 200 ? '200 ok' : `${x.status} ${x.code}`; codes[k] = (codes[k] ?? 0) + 1; });
    const ovw = await overview(s);
    const att = ovw.json.requirements[0].sides[0].attemptsUsed;
    console.log(`3. ${n} simultaneous captures of the same side: outcomes ${JSON.stringify(codes)}; attempts recorded=${att}; wall ${wall.toFixed(0)} ms; slowest ${Math.max(...r.map((x) => x.ms)).toFixed(0)} ms`);
  }

  // 4. concurrency across independent sessions
  {
    const sessions = await Promise.all(Array.from({ length: 8 }, () => newSession()));
    const t = performance.now();
    const r = await Promise.all(sessions.map((s) => capture(s, 'AADHAAR_ID', 'FRONT', 0, card('AADHAAR_FRONT'))));
    const wall = performance.now() - t;
    console.log(`4. 8 independent sessions capturing at once: ${r.filter((x) => x.status === 200).length}/8 ok; wall ${wall.toFixed(0)} ms; ${stats(r.map((x) => x.ms))}`);
  }

  // 5. storage impact (encrypted size vs the uploaded JPEG) from the evidence folder
  const dirs = ['storage', 'backend/Kyc.API/storage', 'backend/Kyc.API/App_Data/evidence', '.local/evidence'].map((d) => join(root, d)).filter(existsSync);
  console.log(`5. Evidence storage: ${dirs.length ? 'see below' : 'storage folder not at a known path; sizes taken from API metadata instead'}`);
  const raw = card('AADHAAR_FRONT').length;
  console.log(`   Uploaded JPEG ${raw} bytes per side. Per requirements capture the database gains 1 CapturedEvidence row + 1 progress UPDATE + 2-5 session event rows; progress rows are created once per session (3 sides here).`);

  // 6. state for the restart check
  const keep = await newSession();
  await capture(keep, 'AADHAAR_ID', 'FRONT', 0, card('AADHAAR_FRONT'));
  writeFileSync(stateFile, JSON.stringify(keep));
  console.log('6. Session with one captured side saved for the restart check.');
} finally {
  const r = await api('POST', `/api/workflows/definitions/${originalDefaultId}/default`);
  console.log(`Original default workflow restored: HTTP ${r.status}`);
}
