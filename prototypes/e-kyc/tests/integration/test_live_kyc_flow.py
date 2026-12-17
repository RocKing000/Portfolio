# Start the stack with Liveness__Enabled=false and FaceMatch__Enabled=false (both on by default): this script uses the
# plain selfie and expects a clean run to pass automatically.
"""Live end-to-end API integration tests.

Exercise the running stack over HTTP: (Angular proxy ->) ASP.NET Core API -> Python service (real local OCR, other
modules mock) -> SQL Server. Document images are synthetic cards with fictitious data (ai-engine/tests/fixtures).

    # direct to the API
    ai-engine\\.venv\\Scripts\\python -m pytest tests/integration -q
    # through the Angular dev-server proxy (Angular -> .NET path)
    set EKYC_BASE_URL=http://localhost:4200 && ai-engine\\.venv\\Scripts\\python -m pytest tests/integration -q

Admin credentials are read from EKYC_ADMIN_USER / EKYC_ADMIN_PASSWORD or from .local/dev-credentials.txt.
"""
from __future__ import annotations

import io
import json
import os
import re
import sys
from pathlib import Path

import httpx
import pytest
from PIL import Image, ImageDraw

BASE = os.environ.get("EKYC_BASE_URL", "http://localhost:5080").rstrip("/")
ROOT = Path(__file__).resolve().parents[2]

# Synthetic identity cards (fictitious data) from the OCR test fixtures.
sys.path.insert(0, str(ROOT / "ai-engine"))
from tests.fixtures.synthetic_cards import card_bytes  # noqa: E402
from tests.fixtures.expected import EXPECTED  # noqa: E402

DOC_TYPES = ("AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID")
# Fictitious identifiers printed on the synthetic cards, and their required masked display.
FULL_IDS = {"AADHAAR": "234567890124", "PAN": "ABCPD1234E", "PASSPORT": "T9876543", "DRIVING_LICENSE": "MH1220190012345",
            "VOTER_ID": "XYZ1234567"}
MASKED_IDS = {"AADHAAR": "XXXX XXXX 0124", "PAN": "XXXXXX234E", "PASSPORT": "XXXX6543", "DRIVING_LICENSE": "XXXXXXXXXXX2345",
              "VOTER_ID": "XXXXXX4567"}


def _card(doc_type: str = "PAN", side: str = "FRONT", **kw) -> bytes:
    """A synthetic card; PAN has no back layout, so its front stands in for the back."""
    return card_bytes(doc_type, "FRONT" if doc_type == "PAN" else side, **kw)


def _compact(text: str) -> str:
    return re.sub(r"[\s\-/.]", "", text).upper()


def _image(seed: int, dark: bool = False) -> bytes:
    """Synthetic test card / face image (no real documents or biometrics)."""
    bg = (8, 8, 8) if dark else (225, 228, 235)
    img = Image.new("RGB", (960, 600), bg)
    if not dark:
        d = ImageDraw.Draw(img)
        d.rectangle([60, 60, 900, 540], outline=(20, 50, 120), width=6)
        d.ellipse([100 + seed % 50, 160, 320, 420], fill=(150, 120, 100))
        for i in range(6):
            d.rectangle([380, 170 + i * 50, 840 - (seed * 7 + i * 30) % 200, 190 + i * 50], fill=(30, 30, 60))
    buf = io.BytesIO()
    img.save(buf, format="JPEG", quality=88)
    return buf.getvalue()


def _admin_credentials() -> tuple[str, str]:
    user, pwd = os.environ.get("EKYC_ADMIN_USER"), os.environ.get("EKYC_ADMIN_PASSWORD")
    if user and pwd:
        return user, pwd
    creds = ROOT / ".local" / "dev-credentials.txt"
    if creds.exists():
        # The seeder appends a new block whenever accounts are (re)created; the last entry is current.
        found = re.findall(r"^(\S+) / (\S+)\s+\(role: Administrator\)", creds.read_text(), re.MULTILINE)
        if found:
            return found[-1]
    pytest.skip("Administrator credentials not available")


@pytest.fixture(scope="module")
def client():
    with httpx.Client(base_url=BASE, timeout=60) as c:
        try:
            c.get("/health/live").raise_for_status()
        except httpx.HTTPError:
            pytest.skip(f"API not reachable at {BASE}")
        yield c


@pytest.fixture(scope="module")
def admin(client):
    user, pwd = _admin_credentials()
    r = client.post("/api/auth/login", json={"userName": user, "password": pwd})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['accessToken']}"}


EXCEPTION_RATIONALE = "No approved method can verify this case, so both images were examined side by side and they agree"


@pytest.fixture(scope="module")
def approver(client):
    """The independent second approver (decision D14), created on the host (docs/programme/SECOND_APPROVAL.md)."""
    user, pwd = os.environ.get("EKYC_APPROVER_USER"), os.environ.get("EKYC_APPROVER_PASSWORD")
    if not (user and pwd):
        pytest.skip("independent approver credentials are not set (EKYC_APPROVER_USER, EKYC_APPROVER_PASSWORD)")
    r = client.post("/api/auth/login", json={"userName": user, "password": pwd})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['accessToken']}"}


def _approve_by_exception(client, admin, approver, sid):
    """Decision D4: nothing passes on its own, so an approval is an exception that a second, independent person grants."""
    requested = _act(client, admin, sid, "REQUEST_EXCEPTION", EXCEPTION_RATIONALE)
    assert requested.status_code == 200, requested.text
    refs = [e["id"] for e in client.get(f"/api/admin/sessions/{sid}", headers=admin).json().get("evidence", []) if e["isCurrent"] and not e["deletedAt"]]
    return client.post(f"/api/reviews/{sid}/actions", headers=approver,
                       json={"action": "APPROVE_EXCEPTION", "comment": "Both images were examined and the request is justified", "evidenceRefs": refs})


@pytest.fixture(scope="module", autouse=True)
def single_document_default(client, admin):
    """This script drives the single-document station path (legacy compatibility set, decision D6): it needs STANDARD_KYC as the
    default for its length and puts the installation's own default back afterwards."""
    definitions = client.get("/api/workflows/definitions", headers=admin).json()
    previous = next((d for d in definitions if d["isDefault"]), None)
    legacy = next(d for d in definitions if d["code"] == "STANDARD_KYC")
    if previous is None or previous["id"] != legacy["id"]:
        assert client.post(f"/api/workflows/definitions/{legacy['id']}/default", headers=admin).status_code == 200
    yield
    if previous is not None and previous["id"] != legacy["id"]:
        client.post(f"/api/workflows/definitions/{previous['id']}/default", headers=admin)


def _new_session(client):
    r = client.post("/api/kyc/sessions")
    assert r.status_code == 201, r.text
    body = r.json()
    return body["session"], {"X-KYC-Session-Token": body["accessToken"]}


def _capture(client, sid, headers, kind, content):
    return client.post(f"/api/kyc/sessions/{sid}/capture", headers=headers,
                       data={"captureType": kind}, files={"file": (f"{kind}.jpg", content, "image/jpeg")})


def test_health_reports_dependencies(client):
    body = client.get("/health").json()
    assert body["checks"]["database"]["status"] == "Healthy"
    assert body["checks"]["processing-service"]["status"] == "Healthy"


def test_complete_kyc_journey(client, admin):
    state, h = _new_session(client)
    sid = state["id"]
    assert state["currentStation"] == "SESSION_INITIALIZATION" and state["status"] == "CREATED"
    assert [s["key"] for s in state["stations"]] == [
        "SESSION_INITIALIZATION", "DOCUMENT_CAPTURE", "DOCUMENT_VERIFICATION",
        "SELFIE_CAPTURE", "BIOMETRIC_VERIFICATION", "VERIFICATION_RESULT"]

    # Session endpoints require the capability token.
    assert client.get(f"/api/kyc/sessions/{sid}").status_code == 403

    state = client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={"cameraCount": 1, "width": 1280, "height": 720}).json()
    assert state["currentStation"] == "DOCUMENT_CAPTURE" and state["expectedCapture"] == "DOCUMENT_FRONT"

    # Out-of-order capture is rejected by the backend workflow engine.
    r = _capture(client, sid, h, "SELFIE", _image(1))
    assert r.status_code == 409 and r.json()["code"] == "CAPTURE_OUT_OF_ORDER"

    state = _capture(client, sid, h, "DOCUMENT_FRONT", _card("AADHAAR")).json()
    assert state["expectedCapture"] == "DOCUMENT_BACK"
    state = _capture(client, sid, h, "DOCUMENT_BACK", _card("AADHAAR", "BACK")).json()
    # Document verification ran automatically (real OCR) and the journey moved on.
    assert state["currentStation"] == "SELFIE_CAPTURE", state
    assert state["stations"][2]["status"] in ("COMPLETED", "MANUAL_REVIEW")
    assert state["documentType"] == "AADHAAR"

    state = _capture(client, sid, h, "SELFIE", _image(4)).json()
    assert state["isTerminal"] and state["currentStation"] == "VERIFICATION_RESULT"
    assert state["status"] in ("COMPLETED", "MANUAL_REVIEW")
    assert state["outcome"] in ("DEMO_PASSED", "MANUAL_REVIEW")
    assert state["isDemo"] is True

    result = client.get(f"/api/kyc/sessions/{sid}/result", headers=h).json()
    # OCR is real now, so not every result is simulated; face match and liveness still are.
    assert result["isDemo"] and not result["allResultsSimulated"]
    assert "NOT an identity verification" in result["disclaimer"]
    assert any(f["field"] == "name" for f in result["extractedFields"])
    # Phase 3 decision: the seeded face match is disabled by default (no similarity shown); legacy liveness is still a mock
    # until Liveness:Enabled is switched on.
    assert result["faceMatch"] is None and result["liveness"]["isMock"]
    assert result["ocr"]["isMock"] is False and result["ocr"]["verificationLabel"] == "OCR: text extracted, not verified"

    events = [e["eventType"] for e in client.get(f"/api/kyc/sessions/{sid}/events", headers=h).json()]
    for expected in ["SESSION_CREATED", "CAMERA_INITIALIZED", "SESSION_STARTED", "DOCUMENT_CAPTURE_STARTED",
                     "DOCUMENT_CAPTURED", "OCR_STARTED", "OCR_COMPLETED", "DOCUMENT_VALIDATED",
                     "SELFIE_CAPTURE_STARTED", "SELFIE_CAPTURED",
                     "LIVENESS_STARTED", "LIVENESS_COMPLETED"]:
        assert expected in events, expected
    assert "FACE_MATCH_COMPLETED" not in events  # not performed in the default workflow
    assert "KYC_COMPLETED" in events or "MANUAL_REVIEW_REQUIRED" in events

    # Administrator can inspect the session, its evidence metadata and stream an image.
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert detail["state"]["reference"] == state["reference"]
    assert len(detail["evidence"]) == 3 and "storageKey" not in detail["evidence"][0]
    img = client.get(f"/api/admin/sessions/{sid}/evidence/{detail['evidence'][0]['id']}", headers=admin)
    if state["outcome"] == "DEMO_PASSED":  # a final decision: the raw images are already destroyed
        assert img.status_code == 410 and all(e["deletedAt"] for e in detail["evidence"])
    else:
        assert img.status_code == 200 and img.headers["content-type"] == "image/jpeg"


def test_dark_document_triggers_retry(client):
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    _capture(client, sid, h, "DOCUMENT_FRONT", _image(5, dark=True))
    state = _capture(client, sid, h, "DOCUMENT_BACK", _image(6, dark=True)).json()
    assert state["currentStation"] == "DOCUMENT_CAPTURE"
    assert state["expectedCapture"] == "DOCUMENT_FRONT"
    assert state["stations"][2]["retriesUsed"] == 1
    assert "No document detected" in state["statusMessage"]
    state = client.post(f"/api/kyc/sessions/{sid}/cancel", headers=h, json={"reason": "test"}).json()
    assert state["status"] == "CANCELLED" and state["outcome"] == "CANCELLED"


def test_rejects_non_image_upload(client):
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    r = _capture(client, sid, h, "DOCUMENT_FRONT", b"%PDF-1.7" + b"0" * 4000)
    assert r.status_code == 400 and r.json()["code"] == "VALIDATION_FAILED"


def test_admin_endpoints_require_authentication(client):
    assert client.get("/api/admin/dashboard").status_code == 401
    assert client.get("/api/workflows/versions").status_code == 401


def test_publish_new_version_snapshot_isolation(client, admin):
    """A session keeps the version it started with; a new session uses the newly published version."""
    old_state, old_h = _new_session(client)
    old_version = old_state["workflowVersion"]

    draft = client.post("/api/workflows/drafts", headers=admin, json={"notes": "integration test"})
    if draft.status_code == 409:  # leftover draft from an earlier run
        versions = client.get("/api/workflows/versions", headers=admin).json()
        client.delete(f"/api/workflows/{next(v['id'] for v in versions if v['status'] == 'DRAFT')}", headers=admin)
        draft = client.post("/api/workflows/drafts", headers=admin, json={"notes": "integration test"})
    assert draft.status_code == 201, draft.text
    draft = draft.json()
    st = next(s for s in draft["stations"] if s["key"] == "DOCUMENT_CAPTURE")
    new_title = f"Document Capture v{draft['versionNumber']}"
    update = {k: st[k] for k in ["instructions", "isEnabled", "captureType", "ocrEnabled", "fraudCheckEnabled",
                                 "faceMatchEnabled", "livenessEnabled", "minConfidence", "livenessThreshold",
                                 "maxRetries", "timeoutSeconds", "failureAction", "alwaysRequireManualReview"]}
    update.update(title=new_title, requireBackSide=False)
    r = client.put(f"/api/workflows/{draft['id']}/stations/DOCUMENT_CAPTURE", headers=admin, json=update)
    assert r.status_code == 200, r.text
    assert client.post(f"/api/workflows/{draft['id']}/publish", headers=admin, json={}).status_code == 200

    # Published versions are immutable.
    r = client.put(f"/api/workflows/{draft['id']}/stations/DOCUMENT_CAPTURE", headers=admin, json=update)
    assert r.status_code == 409 and r.json()["code"] == "VERSION_IMMUTABLE"

    new_state, _ = _new_session(client)
    assert new_state["workflowVersion"] == draft["versionNumber"]
    assert new_state["stations"][1]["title"] == new_title and new_state["stations"][1]["requireBackSide"] is False

    old_again = client.get(f"/api/kyc/sessions/{old_state['id']}", headers=old_h).json()
    assert old_again["workflowVersion"] == old_version
    assert old_again["stations"][1]["requireBackSide"] is True

    audit = client.get("/api/admin/audit-logs", headers=admin).json()["items"]
    assert any(a["action"] == "WORKFLOW_PUBLISHED" for a in audit)
    assert any(a["action"] == "STATION_UPDATED" and "requireBackSide" in (a["newValue"] or "") for a in audit)

    # Restore: publish a version with the back side required again so demos keep the default journey.
    draft2 = client.post("/api/workflows/drafts", headers=admin, json={"notes": "restore defaults"}).json()
    update.update(title="Document Capture", requireBackSide=True)
    client.put(f"/api/workflows/{draft2['id']}/stations/DOCUMENT_CAPTURE", headers=admin, json=update)
    assert client.post(f"/api/workflows/{draft2['id']}/publish", headers=admin, json={}).status_code == 200


# Phase 1.1: review, evidence security

STORAGE = Path(os.environ.get("EKYC_STORAGE_ROOT") or ROOT / "storage")  # set it for an isolated stack


def _review_session(client):
    """Drives a new session into MANUAL_REVIEW: a dark selfie exhausts the biometric retries (mock FAILURE)."""
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    _capture(client, sid, h, "DOCUMENT_FRONT", _card("VOTER_ID"))
    _capture(client, sid, h, "DOCUMENT_BACK", _card("VOTER_ID", "BACK"))
    for _ in range(4):
        state = _capture(client, sid, h, "SELFIE", _image(13, dark=True)).json()
        if state["isTerminal"]:
            break
    assert state["status"] == "MANUAL_REVIEW" and state["reviewStatus"] == "PENDING", state
    return state, h


def _act(client, admin, sid, action, comment, **extra):
    # Decision D4: a decision names the current images it rests on, and a rejection or exception states a reason category.
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    extra.setdefault("evidenceRefs", [e["id"] for e in detail.get("evidence", []) if e["isCurrent"] and not e["deletedAt"]])
    if action in ("REJECT", "REQUEST_EXCEPTION"):
        extra.setdefault("reasonCategory", "DOCUMENT_MISMATCH" if action == "REJECT" else "POLICY_EXCEPTION")
    return client.post(f"/api/reviews/{sid}/actions", headers=admin, json={"action": action, "comment": comment, **extra})


def _clean_session(client):
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    front = _card("PASSPORT")
    _capture(client, sid, h, "DOCUMENT_FRONT", front)
    _capture(client, sid, h, "DOCUMENT_BACK", _card("PASSPORT", "BACK"))
    state = _capture(client, sid, h, "SELFIE", _image(23)).json()
    return state, h, front


def test_review_queue_approve_only_with_a_comment(client, admin, approver):
    state, h = _review_session(client)
    sid = state["id"]

    items, page = [], 1
    while True:  # the queue is paged (100 at most) and keeps earlier undecided cases
        queue = client.get("/api/reviews/queue", headers=admin, params={"status": "PENDING", "page": page, "pageSize": 100}).json()
        items += queue["items"]
        if not queue["items"] or len(items) >= queue["total"]:
            break
        page += 1
    item = next(i for i in items if i["sessionId"] == sid)
    assert item["round"] == 1 and item["reasons"]

    # Only approve or reject, each with a comment; asking the applicant for more information is switched off.
    assert _act(client, admin, sid, "APPROVE", "").status_code == 400
    r = _act(client, admin, sid, "REQUEST_INFO", "Selfie too dark to compare",
             recaptureTarget="SELFIE", applicantMessage="Please retake your selfie facing a window")
    assert r.status_code == 409 and r.json()["code"] == "REQUEST_INFO_DISABLED", r.text

    # An ordinary approval is refused on purpose (decision D4): nothing in this case has passed an approved check.
    r = _act(client, admin, sid, "APPROVE", "Reviewed the document images; approving the demo case")
    assert r.status_code == 409 and r.json()["code"] == "EXCEPTION_REQUIRED", r.text
    r = _approve_by_exception(client, admin, approver, sid)
    assert r.status_code == 200, r.text
    result = client.get(f"/api/kyc/sessions/{sid}/result", headers=h).json()
    assert result["outcome"] == "REVIEW_APPROVED" and result["reviewStatus"] == "APPROVED"
    assert result["isDemo"] and "NOT an identity verification" in result["disclaimer"]

    history = client.get(f"/api/reviews/{sid}", headers=admin).json()
    assert [(x["action"], x["round"]) for x in history] == [("REQUEST_EXCEPTION", 1), ("APPROVE_EXCEPTION", 1)]
    events = [e["eventType"] for e in client.get(f"/api/kyc/sessions/{sid}/events", headers=h).json()]
    assert "REVIEW_APPROVED" in events

    # A decided review cannot be decided again.
    r = _act(client, admin, sid, "REJECT", "This review was decided earlier, so a second decision must be refused")
    assert r.status_code == 409


def test_review_reject_and_audit(client, admin):
    state, _ = _review_session(client)
    sid = state["id"]
    assert _act(client, admin, sid, "COMMENT", "Looking at the document first").status_code == 200
    # A rejection states a real reason, not three words (decision D4).
    assert _act(client, admin, sid, "REJECT", "The selfie was too dark to compare on every attempt, so no comparison was possible").status_code == 200
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert detail["state"]["status"] == "FAILED" and detail["state"]["outcome"] == "REVIEW_REJECTED"
    assert [x["action"] for x in detail["reviewHistory"]] == ["COMMENT", "REJECT"]
    audit = client.get("/api/admin/audit-logs", headers=admin, params={"entityType": "KycSession", "pageSize": 200}).json()["items"]
    assert any(a["action"] == "REVIEW_REJECT" and a["entityId"] == sid for a in audit)


def test_review_endpoints_require_staff(client):
    assert client.get("/api/reviews/queue").status_code == 401
    state, h = _new_session(client)
    # An applicant's session token is not a staff credential.
    assert client.post(f"/api/reviews/{state['id']}/actions", headers=h,
                       json={"action": "APPROVE", "comment": "self-approve"}).status_code == 401


def test_a_clean_journey_goes_to_a_person_and_keeps_the_raw_images(client, admin):
    # No presentation-attack or face-match model is approved, so nothing passes automatically.
    state, _, _ = _clean_session(client)
    sid = state["id"]
    assert state["status"] == "MANUAL_REVIEW" and state["reviewStatus"] == "PENDING", state
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert detail["purge"] is None, detail["purge"]
    assert len(detail["evidence"]) == 3 and not any(e["deletedAt"] for e in detail["evidence"])
    kept = client.get(f"/api/admin/sessions/{sid}/evidence/{detail['evidence'][0]['id']}", headers=admin)
    assert kept.status_code == 200


def test_evidence_encrypted_at_rest_access_logged_and_deletable(client, admin):
    # A cancelled session is finished but not decided: its images follow the retention period and may be deleted.
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    front = _card("PASSPORT")
    _capture(client, sid, h, "DOCUMENT_FRONT", front)
    _capture(client, sid, h, "DOCUMENT_BACK", _card("PASSPORT", "BACK"))
    client.post(f"/api/kyc/sessions/{sid}/cancel", headers=h, json={"reason": "test"})

    files = [p for p in STORAGE.rglob("*") if p.is_file() and sid.replace("-", "") in str(p)]
    if not files:
        pytest.skip("storage directory not local to this test run")
    assert len(files) == 2 and all(p.suffix == ".enc" for p in files)
    for p in files:
        raw = p.read_bytes()
        assert raw[:8] == b"EKYCENC1" and b"\xff\xd8\xff" not in raw[:64]  # no JPEG header on disk

    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert detail["retention"]["onHold"] is False and detail["retention"]["canDelete"] is True and detail["purge"] is None
    doc = next(e for e in detail["evidence"] if e["evidenceType"] == "DOCUMENT_FRONT")
    img = client.get(f"/api/admin/sessions/{sid}/evidence/{doc['id']}", headers=admin)
    assert img.status_code == 200 and img.content == front  # decrypted on the fly, byte-identical
    assert "no-store" in img.headers.get("cache-control", "")
    assert client.get(f"/api/admin/sessions/{sid}/evidence/{doc['id']}").status_code == 401

    # Deletion: reason required, then files gone, metadata kept, further access refused (410) and audited.
    assert client.post(f"/api/admin/sessions/{sid}/evidence/deletions", headers=admin, json={"reason": "x"}).status_code == 400
    r = client.post(f"/api/admin/sessions/{sid}/evidence/deletions", headers=admin, json={"reason": "Integration test cleanup"})
    assert r.status_code == 200 and r.json()["deleted"] == 2, r.text
    assert not any(p.exists() for p in files)
    gone = client.get(f"/api/admin/sessions/{sid}/evidence/{doc['id']}", headers=admin)
    assert gone.status_code == 410 and gone.json()["code"] == "EVIDENCE_DELETED"

    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert all(e["deletedAt"] and e["deletionReason"] == "Integration test cleanup" for e in detail["evidence"])
    actions = [a["action"] for a in detail["evidenceAccessLog"]]
    assert "EVIDENCE_VIEWED" in actions and "EVIDENCE_DELETED" in actions and "EVIDENCE_ACCESS_DENIED" in actions
    assert "EVIDENCE_DELETED" in [e["eventType"] for e in detail["events"]]


def test_evidence_of_an_open_session_cannot_be_deleted(client, admin):
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    _capture(client, sid, h, "DOCUMENT_FRONT", _card("PAN"))
    r = client.post(f"/api/admin/sessions/{sid}/evidence/deletions", headers=admin, json={"reason": "should be refused"})
    assert r.status_code == 409 and r.json()["code"] == "EVIDENCE_ON_HOLD"
    client.post(f"/api/kyc/sessions/{sid}/cancel", headers=h, json={"reason": "test"})


def test_dashboard_reports_review_and_expiry(client, admin):
    d = client.get("/api/admin/dashboard", headers=admin).json()
    for key in ["pendingReview", "infoRequested", "expired", "evidenceRetentionDays", "sessionIdleTimeoutMinutes"]:
        assert key in d
    assert d["evidenceRetentionDays"] == 30 and d["sessionIdleTimeoutMinutes"] == 30


# Phase 2: real OCR


def _ocr_session(client, doc_type, **card_kw):
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    state = _capture(client, sid, h, "DOCUMENT_FRONT", _card(doc_type, **card_kw)).json()
    if doc_type != "PAN":  # a PAN card needs only its front: the journey goes straight on to the selfie
        state = _capture(client, sid, h, "DOCUMENT_BACK", _card(doc_type, "BACK")).json()
    assert state["currentStation"] == "SELFIE_CAPTURE", state.get("statusMessage")
    state = _capture(client, sid, h, "SELFIE", _image(40)).json()
    return state, h


@pytest.mark.parametrize("doc_type", DOC_TYPES)
def test_real_ocr_reads_each_document_type_and_masks_the_identifier(client, admin, doc_type):
    state, h = _ocr_session(client, doc_type)
    sid = state["id"]
    assert state["documentType"] == doc_type
    ocr = client.get(f"/api/kyc/sessions/{sid}/ocr", headers=h).json()
    assert ocr["documentType"] == doc_type and ocr["isMock"] is False and ocr["engine"] == "rapidocr"
    # P0 containment: a PAN's structure and a passport's address-page link cannot be established, so those are held for a person.
    held = {"PAN": "PAN_STRUCTURE_NOT_ESTABLISHED", "PASSPORT": "ADDRESS_PAGE_LINK_UNAVAILABLE"}.get(doc_type)
    assert ocr["recommendedAction"] == ("MANUAL_REVIEW" if held else "PROCEED"), ocr["reviewReasons"] + ocr["retryReasons"]
    assert ocr["reviewReasons"] == ([held] if held else []), ocr["reviewReasons"]
    primary = next(f for f in ocr["fields"] if f["isPrimaryIdentifier"])
    assert primary["value"] is None and primary["maskedValue"] == MASKED_IDS[doc_type]
    # Every non-identifier field on the front matches the fictitious card content.
    values = {f["name"]: f["value"] for f in ocr["fields"]}
    for name, expected in EXPECTED[doc_type].items():
        if name not in (primary["name"], "mrzStatus"):
            assert values.get(name) == expected, name
    assert values.get("mrzStatus", "CHECK_DIGITS_VALID") == "CHECK_DIGITS_VALID"
    assert ocr["canUnmask"] is False  # applicant

    # The full identifier appears in no response an applicant or staff member can get for this session.
    bodies = [client.get(f"/api/kyc/sessions/{sid}{suffix}", headers=h).text for suffix in ("", "/result", "/events", "/ocr")]
    bodies += [client.get(url, headers=admin).text for url in (
        f"/api/admin/sessions/{sid}", f"/api/admin/sessions/{sid}/ocr", "/api/admin/audit-logs?pageSize=200",
        "/api/admin/sessions?pageSize=100", "/api/admin/dashboard", "/api/reviews/queue")]
    for body in bodies:
        assert FULL_IDS[doc_type] not in _compact(body)
    admin_ocr = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()[0]
    # The encrypted full number only exists while the case is undecided; an automated pass destroys it.
    assert admin_ocr["canUnmask"] is (state["status"] == "MANUAL_REVIEW" and doc_type != "AADHAAR")


def test_full_aadhaar_card_goes_to_review_and_keeps_only_last_four(client, admin):
    state, h = _ocr_session(client, "AADHAAR", aadhaar_masked=False)
    assert state["status"] == "MANUAL_REVIEW", state["statusMessage"]
    ocr = client.get(f"/api/kyc/sessions/{state['id']}/ocr", headers=h).json()
    assert "FULL_AADHAAR_VISIBLE" in ocr["reviewReasons"]
    assert any("masked Aadhaar" in g for g in ocr["guidance"])
    detail = client.get(f"/api/admin/sessions/{state['id']}", headers=admin).text
    assert FULL_IDS["AADHAAR"] not in _compact(detail)
    r = client.post(f"/api/admin/sessions/{state['id']}/ocr/{ocr['id']}/unmask", headers=admin,
                    json={"fieldName": "aadhaarNumber", "reason": "Integration test: must be refused"})
    assert r.status_code == 409 and r.json()["code"] == "IDENTIFIER_NOT_UNMASKABLE"


def test_admin_unmask_requires_reason_and_is_audited_without_the_value(client, admin):
    sid, _ = _case_in_review(client)  # the full number is only held while the case is undecided
    ocr = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()[0]
    url = f"/api/admin/sessions/{sid}/ocr/{ocr['id']}/unmask"
    assert client.post(url, headers=admin, json={"fieldName": "passportNumber", "reason": "short"}).status_code == 400
    assert client.post(url, json={"fieldName": "passportNumber", "reason": "No credentials at all"}).status_code == 401
    r = client.post(url, headers=admin, json={"fieldName": "passportNumber", "reason": "Integration test: compare with image"})
    assert r.status_code == 200 and "no-store" in r.headers["cache-control"]
    assert r.json()["value"] == FULL_IDS["PASSPORT"] and r.json()["expiresInSeconds"] > 0
    audit = client.get("/api/admin/audit-logs?pageSize=200", headers=admin).json()["items"]
    entry = next(a for a in audit if a["action"] == "IDENTIFIER_UNMASKED" and a["entityId"] == ocr["id"])
    assert FULL_IDS["PASSPORT"] not in _compact(json.dumps(entry))


def test_unsupported_document_asks_for_a_new_photo(client):
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    receipt = card_bytes("OTHER")
    _capture(client, sid, h, "DOCUMENT_FRONT", receipt)
    state = _capture(client, sid, h, "DOCUMENT_BACK", receipt).json()
    assert state["currentStation"] == "DOCUMENT_CAPTURE" and state["expectedCapture"] == "DOCUMENT_FRONT"
    assert "supported identity document" in state["statusMessage"]
    client.post(f"/api/kyc/sessions/{sid}/cancel", headers=h, json={"reason": "test"})


def test_document_types_and_ocr_configuration_are_read_only(client, admin):
    types = client.get("/api/admin/document-types", headers=admin).json()
    assert {d["id"] for d in types["documents"]} == set(DOC_TYPES)
    cfg = client.get("/api/admin/ocr-configuration", headers=admin).json()
    assert cfg["maskingCanBeDisabled"] is False and cfg["engine"] == "rapidocr" and cfg["engineState"] == "READY"
    assert client.post("/api/admin/ocr-configuration", headers=admin, json={}).status_code == 405


# rule R1: driving licence expiry
def _india_today():
    from datetime import datetime, timedelta, timezone
    return (datetime.now(timezone.utc) + timedelta(hours=5, minutes=30)).date()  # Asia/Kolkata has no DST


def test_expired_driving_licence_is_rejected_and_can_never_be_approved(client, admin):
    from datetime import timedelta

    yesterday = (_india_today() - timedelta(days=1)).strftime("%d/%m/%Y")
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    messages = []
    for _ in range(4):  # 1 attempt + 2 retries, then the station's failure action (manual review)
        _capture(client, sid, h, "DOCUMENT_FRONT", _card("DRIVING_LICENSE", dl_valid_till=yesterday))
        state = _capture(client, sid, h, "DOCUMENT_BACK", _card("DRIVING_LICENSE", "BACK")).json()
        messages.append(state.get("statusMessage") or "")
        if state["expectedCapture"] != "DOCUMENT_FRONT":
            break
    assert "has expired" in messages[0] and "could not be read" not in messages[0], messages
    ocr = client.get(f"/api/kyc/sessions/{sid}/ocr", headers=h).json()
    assert ocr["recommendedAction"] == "REJECT" and ocr["rejectReasons"] == ["DOCUMENT_EXPIRED"]
    assert ocr["expiryStatus"] == "EXPIRED" and ocr["expiryTimeZone"] == "Asia/Kolkata"
    assert ocr["isMock"] is False and ocr["engine"] == "rapidocr"

    if state["expectedCapture"] == "SELFIE":
        state = _capture(client, sid, h, "SELFIE", _image(41)).json()
    assert state["status"] == "MANUAL_REVIEW", state
    r = _act(client, admin, sid, "APPROVE", "Integration test: must be refused")
    assert r.status_code == 409 and r.json()["code"] == "DOCUMENT_EXPIRED", r.text
    # A reviewer cannot type a value read from a document into any request.
    r = _act(client, admin, sid, "APPROVE", "Integration test: must be refused", documentExpiryDate="2035-01-01")
    assert r.status_code == 400 and "documentExpiryDate" in r.text, r.text
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert detail["state"]["reviewStatus"] == "PENDING"
    audit = client.get("/api/admin/audit-logs?pageSize=200", headers=admin).json()["items"]
    assert any(a["action"] == "REVIEW_APPROVAL_BLOCKED" and a["entityId"] == sid for a in audit)
    assert any(a["action"] == "DOCUMENT_EXPIRY_CHECKED" and sid in (a.get("newValue") or "") for a in audit)
    for body in (json.dumps(ocr), json.dumps(audit), json.dumps(detail)):
        assert FULL_IDS["DRIVING_LICENSE"] not in _compact(body)
    assert _act(client, admin, sid, "REJECT", "Integration test: licence expired").status_code == 200


def test_driving_licence_valid_through_today_proceeds(client, admin):
    today = _india_today().strftime("%d/%m/%Y")
    state, h = _ocr_session(client, "DRIVING_LICENSE", dl_valid_till=today)
    ocr = client.get(f"/api/kyc/sessions/{state['id']}/ocr", headers=h).json()
    assert ocr["expiryStatus"] == "VALID" and ocr["expiryCode"] == "EXPIRES_TODAY", ocr
    assert ocr["recommendedAction"] == "PROCEED"


# full text, and purge on the final reviewer decision
def _case_in_review(client):
    """A passport (both pages) whose selfie never becomes usable: it waits for a reviewer, with its OCR text kept."""
    state, h = _new_session(client)
    sid = state["id"]
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={})
    _capture(client, sid, h, "DOCUMENT_FRONT", _card("PASSPORT"))
    _capture(client, sid, h, "DOCUMENT_BACK", _card("PASSPORT", "BACK"))
    for _ in range(4):
        state = _capture(client, sid, h, "SELFIE", _image(13, dark=True)).json()
        if state["isTerminal"]:
            break
    assert state["status"] == "MANUAL_REVIEW", state
    return sid, h


@pytest.mark.parametrize("decision", ["APPROVE", "REJECT"])
def test_full_text_is_kept_while_pending_and_purged_on_the_final_decision(client, admin, decision, request):
    sid, h = _case_in_review(client)
    ocr = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()[0]
    assert ocr["registryVersion"] and ocr["hasText"] is True and ocr["canUnmaskText"] is True
    fields = {f["name"]: f for f in ocr["fields"]}
    assert fields["passportNumber"]["status"] == "USABLE" and fields["passportNumber"]["reconciliation"] == "AGREEMENT"
    assert {f["side"] for f in ocr["fields"]} == {"FRONT", "BACK"} and fields["address"]["value"]

    url = f"/api/admin/sessions/{sid}/ocr/{ocr['id']}/text"
    assert client.get(url).status_code == 401 and client.get(url, headers=h).status_code == 401  # never for applicants
    masked = client.get(url, headers=admin)
    assert masked.status_code == 200 and "no-store" in masked.headers["cache-control"]
    assert masked.json()["unmasked"] is False and {p["side"] for p in masked.json()["pages"]} == {"FRONT", "BACK"}
    assert FULL_IDS["PASSPORT"] not in _compact(masked.text)
    full = client.post(f"{url}/unmask", headers=admin, json={"reason": "Integration test: compare with the page image"})
    assert full.status_code == 200 and full.json()["unmasked"] is True and FULL_IDS["PASSPORT"] in _compact(full.text)

    if decision == "APPROVE":
        r = _approve_by_exception(client, admin, request.getfixturevalue("approver"), sid)
    else:
        r = _act(client, admin, sid, decision, "Integration test: the selfie could not be used, so the case is rejected with a stated reason")
    assert r.status_code == 200, r.text
    # Raw images and unmasked text are gone; masked text, readings and history stay.
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    assert detail["evidence"] and all(e["deletedAt"] for e in detail["evidence"])
    after = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()[0]
    # Decision D1: the readings' values and the kept masked text go too; the structured outcome of each field stays.
    assert after["canUnmaskText"] is False and after["hasText"] is False
    assert [(f["name"], f["status"]) for f in after["fields"]] == [(f["name"], f["status"]) for f in ocr["fields"]]
    assert all(f["value"] is None and f["maskedValue"] is None for f in after["fields"] if f["name"] != "mrzStatus")
    # The text is gone altogether (decision D1): there is nothing left to unmask, and nothing to read.
    assert client.post(f"{url}/unmask", headers=admin, json={"reason": "Integration test: must be gone"}).status_code in (404, 410)
    again = client.get(url, headers=admin)
    assert again.status_code == 404 or again.json()["unmaskedPurgedAt"]
    audit = client.get("/api/admin/audit-logs?pageSize=200", headers=admin).text
    assert "OCR_TEXT_PURGED" in audit and FULL_IDS["PASSPORT"] not in _compact(audit)
