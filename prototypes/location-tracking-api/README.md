# Location Tracking API

A Next.js API service that ingests GPS check-in data and exposes structured endpoints for location tracking and compliance analysis.

**Skills demonstrated:** TypeScript, Next.js App Router, Node.js, REST API design, compliance rule engine, Vercel deployment

---

## What It Does

Takes check-in records (each containing a timestamp and GPS coordinate) and computes per-user and branch-level compliance metrics: attendance rate, late check-ins, off-hours activity, and GPS spoofing detection (static coordinates across all records).

---

## API Endpoints

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/employees` | List all users with latest location and record count |
| GET | `/api/employees/:id` | Full user profile with complete check-in history |
| GET | `/api/stats` | Aggregate compliance report: per-user flags, risk scores, branch centroids |

---

## Compliance Flags

| Code | Trigger | Severity |
|------|---------|----------|
| `LOW_ATTENDANCE` | Attendance rate < 60% | CRITICAL / HIGH |
| `BELOW_AVG_ATTENDANCE` | Rate 60-80% | MEDIUM |
| `FREQUENT_LATE` | >30% check-ins after 09:00 | MEDIUM / HIGH |
| `OFF_HOURS` | Any check-in after 18:00 | LOW |
| `STATIC_GPS` | All coordinates identical (>3 records) | MEDIUM |

---

## Stack

| Layer | Technology |
|-------|------------|
| Framework | Next.js 16 (App Router) |
| Language | TypeScript |
| Runtime | Node.js |
| Deployment | Vercel |

---

## Running Locally

```bash
npm install
npm run dev
```

Open `http://localhost:3000/api/stats` to see the compliance report.

---

## Data

`data/employees.ts` in this public copy contains three synthetic sample records. The production version loads real check-in data from an external source. Real user and organisational data is kept private.
