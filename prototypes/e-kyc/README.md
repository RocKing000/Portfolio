# E-KYC

A local identity verification application for demonstration and development. An applicant photographs an identity document and takes a selfie in the browser. The server reads the document, applies a configurable workflow and sends cases to a reviewer when it cannot decide.

## Important

This is a demonstration build. It does not verify anyone's identity.

1. Use synthetic documents and test data only. Do not use real applicant data.
2. No face matching model is approved, so no face match is made.
3. There is no presentation attack detection, so a passed liveness check does not prove a live person.
4. Document text is read locally and is not verified with the issuer.
5. Document authenticity is not checked.

## What this project is for

A KYC onboarding workflow that is honest about what it cannot verify. The problem is not reading a document; it is making sure a missing, failed or simulated check can never turn into an approval.

| Problem | Approach | Impact |
|---|---|---|
| A browser cannot be trusted to run a KYC flow | The server owns the workflow and picks the document route from the submitted page; idempotency keys, attempt limits, concurrency checks | Steps cannot be skipped or reordered; overlapping requests are tested and safe |
| A failed or unavailable check must not become an approval | Fail-closed decision gate; unavailable, simulated or unapproved checks block; approval needs a second, independent approver | Today no case can be approved automatically, by design |
| Evidence is sensitive | AES-GCM evidence storage, hashed session tokens, deletion of images, biometrics and identifiers after the final decision | Only the minimised decision and audit record remains |
| Long-running work must survive crashes | SQL-backed task queue with leases, heartbeats, retries and an outbox | A worker crash neither loses nor duplicates work |
| OCR is imperfect | Confidence bands with four outcomes: proceed, manual review, retry, reject | On 156 synthetic documents, 0 of 84 proceeded with a wrong identifier or date and 0 of 36 unsupported documents proceeded. A wrong non-critical field still proceeded in 10 of 84 (12%), the main open risk |

OCR figures are synthetic-data results, not real-world accuracy.

| Capability | State |
|---|---|
| OCR and field extraction, document detection, face detection, MRZ parsing, workflow, review, encryption, retention | Implemented |
| Face matching, presentation-attack detection, issuer verification, authenticity checks, speech check | Not implemented; reported as unavailable, never as passed |

Tests (2026-12-17): backend 1134, frontend 284 and AI service 1098 passed, 0 failed. CI runs them on every change to this folder, except two backend suites that need files kept out of this repository and one passport OCR test that currently fails on the Linux runner.

## Reviews and approval

Operators can comment and recommend. Only an administrator can decide. Approving a case that has a check which did not pass, which today means every case, needs a second and independent person who holds separate approval authority. No such account is created on first start: record the administrator's staff reference and create an approver with `launcher\ekyc.ps1 staff` (run `staff list` to see the accounts, then `staff set-person admin <reference>` and `staff create-approver <user> <reference> "<name>"`). Rejection needs one administrator, a reason category and an explanation.

## Parts

- `frontend/angular-app`: Angular 21 web app with the applicant journey and the admin console
- `backend/Kyc.API`: ASP.NET Core 10 REST API and workflow engine, using EF Core with SQL Server LocalDB
- `ai-engine`: Python FastAPI service for local OCR (RapidOCR) and face detection (YuNet)
- `backend/Kyc.Tests`: .NET tests
- `tests`: browser, integration and hardware tests
- `launcher`: Windows scripts that set up, start and stop everything
- `database/scripts`: SQL versions of the database migrations
- `shared`: field definitions used by the services

## Journey

1. Session initialization
2. Document capture
3. Document verification
4. Selfie capture
5. Biometric verification
6. Verification result

Supported documents are Aadhaar, PAN, Indian passport, driving licence and voter ID.

## Requirements

Windows with:

- .NET SDK 10
- Node.js 22.12 or later
- Python 3.11 or later
- SQL Server Express LocalDB
- Chrome or Edge, and a webcam

## Run

```bat
launcher\Start-KYC.bat
launcher\Status-KYC.bat
launcher\Stop-KYC.bat
```

The first start installs the dependencies, creates the database, applies the migrations and creates the accounts.

The database is local and file based. The launcher keeps it in `.local\data`, together with the captured images, the encryption key and the account file, on a LocalDB instance of its own named `EKycLocal`. Set `ConnectionStrings__KycDatabase` to use another database.

- Web app: http://localhost:4200
- Admin console: http://localhost:4200/admin
- API and Swagger: http://localhost:5080/swagger
- Processing service: http://127.0.0.1:8000/health

The processing service accepts only callers that hold the key in `EKYC_SERVICE_KEY`. The launcher creates one in `.local` and gives it to both services. If you start the services yourself, set the same value for both. Mock providers answer only when `EKYC_SYNTHETIC_TEST_MODE=true`, which is for test environments.

Admin and operator passwords are generated on first start and written to `.local\data\credentials.txt`. Logs are in `.local\logs`.

## Secrets and stored data

The keys are generated in `.local`, and captured images are stored encrypted in `.local\data\storage` when the launcher is used (`storage` when the API is started by hand). Neither folder is part of this repository. Keep a copy of the evidence encryption key, because stored images cannot be read without it. Outside development, set `Storage:EncryptionKey` and `Jwt:SigningKey` yourself.

## Image retention

Evidence preservation overrides every setting and deletes nothing when the database is named `EKyc` or `EKyc_OcrDemo` (`EKyc` is the name in `appsettings.json`; the launcher uses `EKyc_Local`) or the storage folder holds a `PRESERVATION-HOLD` file. It cannot be switched off by configuration. A preserved database with pending migrations does not start until it is backed up and started once with `Preservation__AllowMigrations=true`.

For any other store, images are deleted automatically, as set in `appsettings.json`:

- after a final review decision, together with names, dates of birth, addresses, identifiers and recognised text
- 30 days after the last activity, for the images of a case still waiting for a decision
- 30 days after a session finishes, for other captures
- 30 days after expiry, for expired sessions

Replaced captures follow the same events. No shorter period applies to them unless `Retention:SupersededEvidenceRetentionDays` is set.

`Retention__Enabled=false` turns off all automatic deletion, including the purge after a decision. If the setting is missing, nothing is deleted.

No case is approved automatically. No liveness or face-match model is approved, so every completed journey waits for a person.

## Tests

Install the dependencies first by running `launcher\Setup-KYC.bat`.

```bat
cd backend
dotnet test
```

The passport tests use generated images that are not stored in the repository, so create them once before running the Python tests.

```bat
cd ai-engine
.venv\Scripts\python -m modules.passport.datasets.build
.venv\Scripts\python -m modules.passport.datasets.recon_build
.venv\Scripts\python -m pytest -q
```

```bat
cd frontend\angular-app
npx ng test
```

Browser tests run against a separate copy of the application with its own database and ports. Build the API, then from the project root in PowerShell:

```powershell
.\tests\isolated-stack\stack.ps1 start
$env:EKYC_UI_URL = 'http://localhost:4300'
$env:EKYC_API_URL = 'http://localhost:5180'
$env:EKYC_ADMIN_USER = 'admin'
$env:EKYC_ADMIN_PASSWORD = (Get-Content tests\isolated-stack\.state\admin.txt -Raw).Trim()
cd tests\system
npm install
node liveness-browser.e2e.mjs
cd ..\..
.\tests\isolated-stack\stack.ps1 stop
```

Some browser tests need `Liveness__Enabled` or `FaceMatch__Enabled` set to `false` before the start command. The first lines of each script say which.

## Third party model

The face detector in `ai-engine/models/face_detection_yunet` is YuNet from the OpenCV Zoo, published under the MIT licence included beside it. The terms of its training data (WIDER Face) were not separately cleared, so get legal review before any commercial use.
