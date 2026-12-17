"""The whole assessment journey against the RUNNING disposable stack (tests/p0-e2e): Python service -> ASP.NET Core API -> SQL.

Synthetic cards and drawn faces only. It shows that the steps are connected and that what cannot be established is said to be
unestablished. It does not show that anything is genuine, that attacks are resisted, or that any check is accurate.

    set Liveness__BlinkExperimental=false   (the drawn face cannot blink)
    . tests/p0-e2e/stack.ps1 start
    set EKYC_BASE_URL=http://localhost:5190, EKYC_ADMIN_USER, EKYC_ADMIN_PASSWORD, EKYC_APPROVER_USER, EKYC_APPROVER_PASSWORD
    (the approver account is made with: dotnet Kyc.API.dll staff create-approver ..., after staff set-person admin ...)
    ai-engine\\.venv\\Scripts\\python -m pytest tests/integration/test_assessment_journey_live.py -q -s

The first test leaves one case waiting for review for the browser test (tests/system/assessments.e2e.mjs).
"""
from __future__ import annotations

import io
import json
import os
import sys
import time
import uuid
from pathlib import Path

import httpx
import pytest

BASE = os.environ.get("EKYC_BASE_URL", "http://localhost:5190").rstrip("/")
ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "ai-engine"))
from modules.ocr.synthetic import TEST_PAN  # noqa: E402
from tests.fixtures.synthetic_cards import card_bytes  # noqa: E402
from tests.fixtures.synthetic_faces import face_jpeg  # noqa: E402

pytestmark = pytest.mark.skipif(not BASE.endswith(":5190"), reason="run against the disposable P0 stack only (port 5190)")


@pytest.fixture(scope="module")
def client():
    with httpx.Client(base_url=BASE, timeout=180) as c:
        try:
            c.get("/health/live").raise_for_status()
        except httpx.HTTPError:
            pytest.skip(f"API not reachable at {BASE}")
        yield c


def sign_in(client, user_env, password_env):
    user, password = os.environ.get(user_env), os.environ.get(password_env)
    assert user and password, f"set {user_env} and {password_env}"
    r = client.post("/api/auth/login", json={"userName": user, "password": password})
    assert r.status_code == 200, r.status_code
    return {"Authorization": f"Bearer {r.json()['accessToken']}"}


@pytest.fixture(scope="module")
def admin(client):
    return sign_in(client, "EKYC_ADMIN_USER", "EKYC_ADMIN_PASSWORD")


@pytest.fixture(scope="module")
def approver(client):
    return sign_in(client, "EKYC_APPROVER_USER", "EKYC_APPROVER_PASSWORD")


def ok(response):
    assert response.is_success, f"{response.request.url.path}: {response.status_code} {response.text[:400]}"
    return response.json()


def requirement(key, doc, order, *sides):
    return {"key": key, "name": key, "documentType": doc, "isRequired": True, "displayOrder": order, "instructions": None,
            "alternativeGroup": None, "minOcrConfidence": None, "minImageQuality": None, "recaptureAllowed": True, "maxAttempts": 3,
            "ocrProfile": None, "requiredFields": [], "validationPolicy": None,
            "sides": [{"sideKey": s, "label": s, "instruction": None, "sequence": i + 1, "isRequired": True} for i, s in enumerate(sides)]}


@pytest.fixture(scope="module")
def two_document_workflow(client, admin):
    """Published and made the default only for the length of this module; the seeded default is put back."""
    code = "ASSESS_" + uuid.uuid4().hex[:8].upper()
    draft = ok(client.post("/api/workflows", headers=admin, json={"code": code, "name": code, "description": "assessment journey"}))
    ok(client.put(f"/api/workflows/{draft['id']}/requirements", headers=admin, json={"requirements": [
        requirement("PAN_ID", "PAN", 1, "FRONT"), requirement("AADHAAR_ID", "AADHAAR", 2, "FRONT", "BACK")]}))
    published = ok(client.post(f"/api/workflows/{draft['id']}/publish", headers=admin, json={"comment": None}))
    client.post(f"/api/workflows/definitions/{published['workflowDefinitionId']}/default", headers=admin).raise_for_status()
    yield code
    seeded = next(d for d in ok(client.get("/api/workflows/definitions", headers=admin)) if d["code"] == "STANDARD_KYC")
    client.post(f"/api/workflows/definitions/{seeded['id']}/default", headers=admin).raise_for_status()


def run_applicant(client) -> tuple[str, dict]:
    """Capture both documents and perform the head-movement challenge with drawn faces."""
    body = ok(client.post("/api/kyc/sessions"))
    headers = {"X-KYC-Session-Token": body["accessToken"]}
    sid = body["session"]["id"]
    ok(client.post(f"/api/kyc/sessions/{sid}/start", headers=headers, json={"cameraCount": 1, "width": 1280, "height": 720}))
    for key, doc, sides in (("PAN_ID", "PAN", ["FRONT"]), ("AADHAAR_ID", "AADHAAR", ["FRONT", "BACK"])):
        for side in sides:
            ok(client.post(f"/api/kyc/sessions/{sid}/requirements/{key}/sides/{side}/capture", headers=headers,
                           data={"expectedAttempt": "0"}, files={"file": ("capture.jpg", card_bytes(doc, side), "image/jpeg")}))

    # The product's automated challenge: one frame at a time, following the instruction the server gives.
    view = ok(client.post(f"/api/kyc/sessions/{sid}/liveness/stream", headers=headers))["liveness"]
    asked = []
    for sequence in range(1, 61):
        if view["outcome"]:
            break
        instruction = view["instruction"].lower()
        if instruction not in asked:
            asked.append(instruction)
        yaw = 0.8 if "left" in instruction else -1.0 if "right" in instruction else 0.0
        blink = "blink" in instruction and sequence % 3 == 0
        frame = face_jpeg(yaw=yaw, eyes_closed=blink, brightness=sequence % 7)
        view = ok(client.post(f"/api/kyc/sessions/{sid}/liveness/stream/{view['challengeId']}/frames", headers=headers,
                              data={"sequence": str(sequence)}, files={"frame": ("frame.jpg", frame, "image/jpeg")}))["liveness"]
        time.sleep(0.25)
    print("\nchallenge:", asked, "->", view["outcome"], view.get("reasonCodes"))
    if view["outcome"] == "RETRY_REQUIRED" or not view["outcome"]:
        ok(client.post(f"/api/kyc/sessions/{sid}/liveness/assist", headers=headers,
                       files={"frame": ("frame.jpg", face_jpeg(), "image/jpeg")}))
        print("asked for a person instead")
    return sid, ok(client.get(f"/api/kyc/sessions/{sid}", headers=headers))


def assessments(client, staff, sid):
    return ok(client.get(f"/api/reviews/{sid}/assessments", headers=staff))


def table(view):
    for item in view["items"]:
        a = item["assessment"]
        print(f"  {a.get('requirementKey') or '-':<11} {a.get('pageKey') or '-':<6} {a['assessmentType']:<23} "
              f"{(a.get('fieldKey') or ''):<22} {a['outcome']:<14} {a['reasonCode']}")
    for m in view["missing"]:
        print(f"  MISSING {m['assessmentType']} {m.get('requirementKey') or ''} {m.get('pageKey') or ''}")


def test_every_assessment_is_recorded_and_nothing_passes(client, admin, two_document_workflow):
    sid, session = run_applicant(client)
    assert session["status"] == "MANUAL_REVIEW", session["status"]
    view = assessments(client, admin, sid)
    print(f"case {sid}")
    table(view)

    items = [i["assessment"] for i in view["items"]]
    by_type = {}
    for a in items:
        by_type.setdefault(a["assessmentType"], []).append(a)
    for expected in ("DOCUMENT_CLASSIFICATION", "CAPTURE_QUALITY", "OCR_EXTRACTION", "DOCUMENT_STRUCTURE", "CROSS_DOCUMENT",
                     "ACTIVE_LIVENESS", "PRESENTATION_ATTACK", "INJECTION_REPLAY", "FACE_MATCH"):
        assert expected in by_type, f"no {expected} record"
    assert not view["allMandatorySatisfied"] and not view["missing"]
    assert [a for a in items if a["outcome"] == "PASSED" and a["assessmentType"] != "CROSS_DOCUMENT"] == []
    assert all(a["outcome"] != "PASSED" for a in by_type["CROSS_DOCUMENT"] if not a.get("fieldKey"))
    # No face-comparison model and no approved attack detector exist.
    assert {a["outcome"] for a in by_type["FACE_MATCH"]} <= {"UNAVAILABLE", "INCONCLUSIVE"}
    assert by_type["PRESENTATION_ATTACK"][0]["outcome"] in ("UNAVAILABLE", "SIMULATED")
    # The challenge was completed, which is still not a pass; repeated frames were looked for, which is not injection detection.
    assert by_type["ACTIVE_LIVENESS"][0]["reasonCode"].startswith("CHALLENGE_COMPLETED"), by_type["ACTIVE_LIVENESS"][0]["reasonCode"]
    assert by_type["INJECTION_REPLAY"][0]["reasonCode"] == "NO_APPROVED_INJECTION_DETECTOR"
    assert by_type["INJECTION_REPLAY"][0]["outcome"] == "UNAVAILABLE"
    assert by_type["SPOKEN_RESPONSE"][0]["outcome"] == "UNAVAILABLE"
    assert TEST_PAN not in json.dumps(items)
    Path(ROOT / "tests" / "p0-e2e" / ".state" / "assessment-case.txt").write_text(sid)


def test_exception_second_approval_audit_and_removal_of_captures(client, admin, approver, two_document_workflow):
    sid, _ = run_applicant(client)
    before = assessments(client, admin, sid)
    detail = ok(client.get(f"/api/admin/sessions/{sid}", headers=admin))
    evidence = [e["id"] for e in detail["evidence"] if e["isCurrent"] and not e["deletedAt"]]
    assert evidence

    act = lambda who, action, **extra: client.post(f"/api/reviews/{sid}/actions", headers=who, json={  # noqa: E731
        "action": action, "comment": "No approved method can verify this case, so every image was examined side by side",
        "evidenceRefs": evidence, **extra})
    assert not act(admin, "APPROVE").is_success
    ok(act(admin, "REQUEST_EXCEPTION", reasonCategory="POLICY_EXCEPTION"))
    assert act(admin, "APPROVE_EXCEPTION").status_code == 403, "the requester approved their own request"
    ok(act(approver, "APPROVE_EXCEPTION"))

    events = ok(client.get(f"/api/reviews/{sid}/decision", headers=admin))["events"]
    decision = next(e for e in events if e["eventType"] == "DECISION")
    assert decision["resultingState"] == "APPROVED" and decision["actorId"] != decision["secondApproverId"]
    assert sum(e["eventType"] == "CHECK_RECORDED" for e in events) >= len(before["items"])
    assert TEST_PAN not in json.dumps(events)

    # The product removes captures after a final decision; in this disposable stack the worker runs every 30 seconds.
    deadline = time.time() + 150
    while True:
        kept = [e for e in ok(client.get(f"/api/admin/sessions/{sid}", headers=admin))["evidence"] if not e["deletedAt"]]
        if not kept or time.time() > deadline:
            break
        time.sleep(3)
    assert not kept, f"{len(kept)} images still held"
    after = assessments(client, admin, sid)
    assert [(i["assessment"]["assessmentId"], i["assessment"]["outcome"]) for i in after["items"]] == \
           [(i["assessment"]["assessmentId"], i["assessment"]["outcome"]) for i in before["items"]]
    assert all(v["value"] != "SAMPLE PERSON" for v in after["sourceValues"])
    assert client.post(f"/api/reviews/{sid}/assessments/refresh", headers=admin).status_code == 409
