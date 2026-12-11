# E-KYC

A local identity verification application for demonstration and development. An applicant photographs an identity document and takes a selfie in the browser. The server reads the document, applies a configurable workflow and sends cases to a reviewer when it cannot decide.

## Important

This is a demonstration build. It does not verify anyone's identity.

1. Use synthetic documents and test data only. Do not use real applicant data.
2. No face matching model is approved, so no face match is made.
3. There is no presentation attack detection, so a passed liveness check does not prove a live person.
4. Document text is read locally and is not verified with the issuer.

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

The first start installs the dependencies, creates the `EKyc` database, applies the migrations and creates the accounts.

- Web app: http://localhost:4200
- Admin console: http://localhost:4200/admin
- API and Swagger: http://localhost:5080/swagger
- Processing service: http://127.0.0.1:8000/docs

Admin and operator passwords are generated on first start and written to `.local\dev-credentials.txt`. Logs are in `.local\logs`.

## Secrets and stored data

The encryption key and signing key are generated in `.local`, and captured images are stored encrypted in `storage`. Neither folder is part of this repository. Keep a copy of the evidence encryption key, because stored images cannot be read without it. Outside development, set `Storage:EncryptionKey` and `Jwt:SigningKey` yourself.

## Image retention

Images are deleted automatically:

- after a final review decision
- 7 days after a session finishes, for replaced captures
- 30 days after a session finishes, for other captures
- 30 days after expiry, for expired sessions

To start without scheduled deletion, set this before starting:

```powershell
$env:Retention__Enabled = 'false'
```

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
