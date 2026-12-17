"""P0 containment, validated against the RUNNING disposable stack (tests/p0-e2e): Python service -> ASP.NET Core API -> SQL.

Synthetic cards and faces only. Nothing here establishes authenticity; it checks that what cannot be established is held for
a person and that simulated results are never reported as passed.

    . tests/p0-e2e/stack.ps1 start      (with Liveness__Enabled=false and FaceMatch__Enabled=false)
    set EKYC_BASE_URL=http://localhost:5190 && set EKYC_PROCESSING_URL=http://127.0.0.1:8110
    ai-engine\\.venv\\Scripts\\python -m pytest tests/integration/test_p0_containment_live.py -q
"""
from __future__ import annotations

import io
import os
import sys
import uuid
from pathlib import Path

import httpx
import pytest
from PIL import Image, ImageDraw

BASE = os.environ.get("EKYC_BASE_URL", "http://localhost:5190").rstrip("/")
PROCESSING = os.environ.get("EKYC_PROCESSING_URL", "http://127.0.0.1:8110").rstrip("/")
# The processing service accepts callers that hold the shared key (decision D11).
SERVICE_HEADERS = {"X-EKYC-Service-Key": os.environ.get("EKYC_SERVICE_KEY", "")}
ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "ai-engine"))
from modules.ocr.synthetic import MRZ_LINES, TEST_PAN, TEST_PASSPORT  # noqa: E402
from tests.fixtures.synthetic_cards import CARD_H, CARD_W, _font, _place, card_bytes, layout  # noqa: E402

pytestmark = pytest.mark.skipif(not BASE.endswith(":5190"), reason="run against the disposable P0 stack only (port 5190)")


# synthetic pages
def page(lines: list[str], colour=(205, 205, 205)) -> bytes:
    """A plain page of text, with no card layout at all."""
    img = Image.new("RGB", (CARD_W, CARD_H), colour)
    d = ImageDraw.Draw(img)
    d.rectangle([0, 0, CARD_W - 1, CARD_H - 1], outline=(120, 120, 120), width=4)
    for i, text in enumerate(lines):
        d.text((60, 60 + i * 60), text, fill=(20, 20, 30), font=_font(32))
    out = io.BytesIO()
    _place(img).save(out, "JPEG", quality=90)
    return out.getvalue()


def passport_front(edit=None, drop_mrz=False, mrz=None) -> bytes:
    """The synthetic passport data page, optionally altered (text of the printed items, or the MRZ lines)."""
    colour, items, mono = layout("PASSPORT", "FRONT")
    items = [(edit.get(t, t) if edit else t, x, y, s) for t, x, y, s in items]
    if drop_mrz:
        mono = []
    elif mrz:
        mono = [(mrz[0], *mono[0][1:]), (mrz[1], *mono[1][1:])]
    img = Image.new("RGB", (CARD_W, CARD_H), colour)
    d = ImageDraw.Draw(img)
    d.rectangle([0, 0, CARD_W - 1, CARD_H - 1], outline=(120, 120, 120), width=4)
    d.rectangle([60, 75, 280, 340], fill=(200, 200, 205), outline=(150, 150, 150))
    for text, x, y, size in items:
        d.text((x, y), text, fill=(20, 20, 30), font=_font(size))
    for text, x, y, size in mono:
        d.text((x, y), text, fill=(10, 10, 10), font=_font(size, mono=True))
    out = io.BytesIO()
    _place(img).save(out, "JPEG", quality=90)
    return out.getvalue()


def face() -> bytes:
    from tests.fixtures.synthetic_faces import face_jpeg
    return face_jpeg()


# API helpers
@pytest.fixture(scope="module")
def client():
    with httpx.Client(base_url=BASE, timeout=120) as c:
        try:
            c.get("/health/live").raise_for_status()
        except httpx.HTTPError:
            pytest.skip(f"API not reachable at {BASE}")
        yield c


@pytest.fixture(scope="module")
def admin(client):
    user, pwd = os.environ.get("EKYC_ADMIN_USER"), os.environ.get("EKYC_ADMIN_PASSWORD")
    assert user and pwd, "set EKYC_ADMIN_USER and EKYC_ADMIN_PASSWORD (from tests/p0-e2e/.state/admin.txt)"
    r = client.post("/api/auth/login", json={"userName": user, "password": pwd})
    assert r.status_code == 200, r.status_code
    return {"Authorization": f"Bearer {r.json()['accessToken']}"}


@pytest.fixture(scope="module", autouse=True)
def single_document_default(client, admin):
    """The passport and station tests below use the single-document path (legacy compatibility set, decision D6): the old workflow
    is the default for this module and the installation's own default is put back afterwards."""
    definitions = client.get("/api/workflows/definitions", headers=admin).json()
    previous = next((d for d in definitions if d["isDefault"]), None)
    legacy = next(d for d in definitions if d["code"] == "STANDARD_KYC")
    if previous is None or previous["id"] != legacy["id"]:
        assert client.post(f"/api/workflows/definitions/{legacy['id']}/default", headers=admin).status_code == 200
    yield
    if previous is not None and previous["id"] != legacy["id"]:
        client.post(f"/api/workflows/definitions/{previous['id']}/default", headers=admin)


def new_session(client):
    r = client.post("/api/kyc/sessions")
    assert r.status_code == 201, r.text
    body = r.json()
    h = {"X-KYC-Session-Token": body["accessToken"]}
    state = client.post(f"/api/kyc/sessions/{body['session']['id']}/start", headers=h, json={"cameraCount": 1, "width": 1280, "height": 720}).json()
    return state["id"], h


def capture(client, sid, h, kind, content):
    return client.post(f"/api/kyc/sessions/{sid}/capture", headers=h, data={"captureType": kind},
                       files={"file": (f"{kind}.jpg", content, "image/jpeg")})


def ocr(client, sid, h):
    r = client.get(f"/api/kyc/sessions/{sid}/ocr", headers=h)
    return r.json() if r.status_code == 200 else None


def legacy_documents(client, front: bytes, back: bytes | None):
    """Default (single-document) workflow up to the end of document verification. Returns (session id, headers, responses)."""
    sid, h = new_session(client)
    responses = [capture(client, sid, h, "DOCUMENT_FRONT", front)]
    if back is not None and responses[0].status_code == 200:
        responses.append(capture(client, sid, h, "DOCUMENT_BACK", back))
    return sid, h, responses


def code(response) -> str | None:
    try:
        return response.json().get("code")
    except Exception:
        return None


def reasons(o) -> set[str]:
    return set(o["reviewReasons"]) | set(o["retryReasons"]) | set(o.get("outcomeReasons") or [])


# Passport, through the default workflow ---------------------------------------------------------------------------------
def test_passport_correct_pages_are_held_because_the_address_page_cannot_be_linked(client):
    sid, h, rs = legacy_documents(client, card_bytes("PASSPORT"), card_bytes("PASSPORT", "BACK"))
    assert all(r.status_code == 200 for r in rs), [r.text for r in rs]
    o = ocr(client, sid, h)
    assert o["documentType"] == "PASSPORT" and o["recommendedAction"] == "MANUAL_REVIEW", o["recommendedAction"]
    assert "ADDRESS_PAGE_LINK_UNAVAILABLE" in o["reviewReasons"], o["reviewReasons"]
    mrz = next(f for f in o["fields"] if f["name"] == "mrzStatus")
    assert mrz["value"] == "CHECK_DIGITS_VALID"  # valid check digits did not make the page link available


@pytest.mark.parametrize("name,front,expected", [
    ("failed MRZ check digit", lambda: passport_front(mrz=(MRZ_LINES[0], MRZ_LINES[1][:-1] + str((int(MRZ_LINES[1][-1]) + 1) % 10))), "MRZ_CHECKSUM_FAILED"),
    ("MRZ not present", lambda: passport_front(drop_mrz=True), "MRZ_NOT_READ"),
    ("printed number conflicts with MRZ", lambda: passport_front(edit={TEST_PASSPORT: "T9876549"}), "VIZ_MRZ_CONFLICT"),
])
def test_passport_data_page_problems_go_to_review(client, name, front, expected):
    sid, h, rs = legacy_documents(client, front(), card_bytes("PASSPORT", "BACK"))
    assert all(r.status_code == 200 for r in rs), (name, [r.text for r in rs])
    o = ocr(client, sid, h)
    assert o["recommendedAction"] != "PROCEED", name
    assert any(expected in r for r in reasons(o)), (name, reasons(o))


@pytest.mark.parametrize("name,back", [
    ("electricity bill", lambda: page(["TESTCITY POWER DISTRIBUTION", "Electricity Bill", "Address", "12 DEMO STREET", "Amount Due 100.00"], (240, 240, 235))),
    ("Aadhaar back", lambda: card_bytes("AADHAAR", "BACK")),
])
def test_another_document_cannot_be_the_passport_address_page(client, name, back):
    sid, h, rs = legacy_documents(client, card_bytes("PASSPORT"), back())
    # The single-document capture endpoint takes the image; the analysis is what must refuse to count it as an address page.
    assert [r.status_code for r in rs] == [200, 200], (name, [r.text[:200] for r in rs])
    o = ocr(client, sid, h)
    assert o["recommendedAction"] == "MANUAL_REVIEW", (name, o["recommendedAction"])
    assert "ADDRESS_PAGE_NOT_IDENTIFIED" in o["reviewReasons"] and "ADDRESS_PAGE_LINK_UNAVAILABLE" not in o["reviewReasons"], (name, reasons(o))


@pytest.mark.parametrize("name,back", [
    ("electricity bill", lambda: page(["TESTCITY POWER DISTRIBUTION", "Electricity Bill", "Address", "12 DEMO STREET"], (240, 240, 235))),
    ("Aadhaar back", lambda: card_bytes("AADHAAR", "BACK")),
])
def test_the_capture_check_refuses_another_document_as_the_second_passport_page(name, back):
    r = httpx.post(headers=SERVICE_HEADERS, url=f"{PROCESSING}/api/v1/capture/check", timeout=60, json={
        "image": b64(back()), "kind": "DOCUMENT", "documentType": "PASSPORT", "primarySide": False}).json()
    assert r["ready"] is False and r["issues"] == ["WRONG_PAGE"], (name, r)


# PAN ---------------------------------------------------------------------------------------------------------------------
def test_pan_wording_on_a_blank_page_does_not_proceed(client):
    sid, h, rs = legacy_documents(client, page(["INCOME TAX DEPARTMENT", "Permanent Account Number", TEST_PAN]), None)
    assert rs[0].status_code == 200
    o = ocr(client, sid, h)
    assert o["recommendedAction"] == "MANUAL_REVIEW", o["recommendedAction"]
    assert "PAN_STRUCTURE_NOT_ESTABLISHED" in o["reviewReasons"], reasons(o)


def test_a_complete_synthetic_pan_is_still_held_for_review(client):
    sid, h, rs = legacy_documents(client, card_bytes("PAN"), None)
    o = ocr(client, sid, h)
    assert o["documentType"] == "PAN" and o["recommendedAction"] == "MANUAL_REVIEW"
    assert o["reviewReasons"] == ["PAN_STRUCTURE_NOT_ESTABLISHED"], o["reviewReasons"]


# Processing service directly: Aadhaar front-only, simulated status --------------------------------------------------------
def b64(raw: bytes) -> dict:
    import base64
    return {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}


def test_python_holds_an_aadhaar_without_its_back():
    r = httpx.post(headers=SERVICE_HEADERS, url=f"{PROCESSING}/api/v1/document/analyze", timeout=120,
                   json={"documentTypeHint": "AADHAAR", "images": [{"side": "FRONT", "image": b64(card_bytes("AADHAAR"))}]}).json()
    assert r["recommendedAction"] == "MANUAL_REVIEW" and "AADHAAR_BACK_NOT_PROVIDED" in r["reviewReasons"]


@pytest.mark.parametrize("path,extra", [("/api/v1/document/detect", {}), ("/api/v1/document/qr", {"documentType": "AADHAAR", "side": "BACK"}),
                                        ("/api/v1/document/fraud", {"documentType": "PAN"})])
def test_python_mock_outputs_are_simulated(path, extra):
    r = httpx.post(headers=SERVICE_HEADERS, url=f"{PROCESSING}{path}", timeout=60, json={"image": b64(card_bytes("PAN")), "scenario": "SUCCESS", **extra}).json()
    assert r["isMock"] is True and r["status"] == "SIMULATED"


# Workflow requirements ----------------------------------------------------------------------------------------------------
def side(key, seq, required=True):
    return {"sideKey": key, "label": key, "instruction": None, "sequence": seq, "isRequired": required}


def requirement(key, doc, order, sides, group=None):
    return {"key": key, "name": key, "documentType": doc, "isRequired": True, "displayOrder": order, "instructions": None,
            "alternativeGroup": group, "minOcrConfidence": None, "minImageQuality": None, "recaptureAllowed": True, "maxAttempts": 3,
            "ocrProfile": None, "requiredFields": [], "validationPolicy": None, "sides": sides}


def draft(client, admin, reqs):
    code_ = "P0E2E_" + uuid.uuid4().hex[:8].upper()
    d = client.post("/api/workflows", headers=admin, json={"code": code_, "name": f"P0 {code_}", "description": "p0 e2e"}).json()
    put = client.put(f"/api/workflows/{d['id']}/requirements", headers=admin, json={"requirements": reqs})
    return d, put


@pytest.mark.parametrize("name,sides", [
    ("front only", [side("FRONT", 1)]),
    ("back optional", [side("FRONT", 1), side("BACK", 2, required=False)]),
])
def test_an_aadhaar_workflow_cannot_be_published_without_a_mandatory_back(client, admin, name, sides):
    d, put = draft(client, admin, [requirement("AADHAAR_ID", "AADHAAR", 1, sides)])
    report = client.post(f"/api/workflows/{d['id']}/validate", headers=admin).json() if put.status_code == 200 else None
    if report is not None:
        assert report["isValid"] is False and any("BACK" in e["message"] for e in report["errors"]), (name, report)
        assert client.post(f"/api/workflows/{d['id']}/publish", headers=admin, json={"notes": None}).status_code >= 400
    else:
        assert put.status_code in (400, 422), (name, put.status_code)


@pytest.fixture()
def two_document_workflow(client, admin):
    """PAN and a two-sided Aadhaar, both mandatory; made the default only while the test runs."""
    reqs = [requirement("PAN_ID", "PAN", 1, [side("FRONT", 1)]),
            requirement("AADHAAR_ID", "AADHAAR", 2, [side("FRONT", 1), side("BACK", 2)])]
    d, put = draft(client, admin, reqs)
    assert put.status_code == 200, put.text
    pub = client.post(f"/api/workflows/{d['id']}/publish", headers=admin, json={"notes": None})
    assert pub.status_code == 200, pub.text
    definitions = client.get("/api/workflows/definitions", headers=admin).json()
    previous = next(x for x in definitions if x["isDefault"])
    assert client.post(f"/api/workflows/definitions/{pub.json()['workflowDefinitionId']}/default", headers=admin).status_code == 200
    try:
        yield
    finally:
        client.post(f"/api/workflows/definitions/{previous['id']}/default", headers=admin)


def requirement_capture(client, sid, h, key, side_key, content, attempt=0):
    return client.post(f"/api/kyc/sessions/{sid}/requirements/{key}/sides/{side_key}/capture", headers=h,
                       data={"expectedAttempt": str(attempt)}, files={"file": ("c.jpg", content, "image/jpeg")})


def overview(client, sid, h):
    return client.get(f"/api/kyc/sessions/{sid}/requirements", headers=h).json()


def test_one_document_or_one_side_does_not_complete_a_two_document_case(client, two_document_workflow):
    sid, h = new_session(client)
    r = requirement_capture(client, sid, h, "PAN_ID", "FRONT", card_bytes("PAN"))
    assert r.status_code == 200, r.text
    ov = overview(client, sid, h)
    states = {i["key"]: i["state"] for i in ov["requirements"]}
    assert states["AADHAAR_ID"] != "COMPLETE", states
    r = requirement_capture(client, sid, h, "AADHAAR_ID", "FRONT", card_bytes("AADHAAR"))
    assert r.status_code == 200, r.text
    ov = overview(client, sid, h)
    aadhaar = next(i for i in ov["requirements"] if i["key"] == "AADHAAR_ID")
    assert aadhaar["state"] != "COMPLETE" and any(s["sideKey"] == "BACK" and s["status"] == "PENDING" for s in aadhaar["sides"]), aadhaar
    state = client.get(f"/api/kyc/sessions/{sid}", headers=h).json()
    assert state["currentStation"] == "DOCUMENT_CAPTURE" and not state["isTerminal"]


def test_full_two_document_case_is_held_for_a_person_with_simulated_checks_reported_as_such(client, admin, two_document_workflow):
    sid, h = new_session(client)
    for key, side_key, raw in [("PAN_ID", "FRONT", card_bytes("PAN")), ("AADHAAR_ID", "FRONT", card_bytes("AADHAAR")),
                               ("AADHAAR_ID", "BACK", card_bytes("AADHAAR", "BACK"))]:
        r = requirement_capture(client, sid, h, key, side_key, raw)
        assert r.status_code == 200, (key, side_key, r.text[:300])
    final = capture(client, sid, h, "SELFIE", face())
    assert final.status_code == 200, final.text[:300]
    state = final.json()
    assert state["isTerminal"], state["currentStation"]
    assert state["outcome"] == "MANUAL_REVIEW" and state["status"] == "MANUAL_REVIEW", (state["status"], state["outcome"])

    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    mocks = [c for c in detail["allChecks"] if c["isMock"]]
    assert mocks, "the mock services ran"
    assert all(c["status"] == "SIMULATED" for c in mocks), [(c["checkType"], c["status"]) for c in mocks]
    assert not any(c["isMock"] and c["status"] == "PASSED" for c in detail["allChecks"])
    result = client.get(f"/api/kyc/sessions/{sid}/result", headers=h).json()
    assert all(c["status"] == "SIMULATED" for c in result["checks"] if c["isMock"])
    # Each document has its own reading and outcome; the reasons are visible to the reviewer.
    readings = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()
    by_key = {o["requirementKey"]: o for o in readings}
    assert set(by_key) == {"PAN_ID", "AADHAAR_ID"}
    assert by_key["PAN_ID"]["requirementOutcome"] == "REVIEW" and "PAN_STRUCTURE_NOT_ESTABLISHED" in reasons(by_key["PAN_ID"])
    # The review queue holds the session.
    queue = client.get("/api/reviews/queue", headers=admin, params={"pageSize": 200}).json()
    items = queue["items"] if isinstance(queue, dict) else queue
    assert any(str(i.get("sessionId", i.get("id"))) == sid for i in items), "session is in the review queue"
