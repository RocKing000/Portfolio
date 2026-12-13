"""Contract tests for the mock processing API."""
from __future__ import annotations

import base64
import io
import os

os.environ.setdefault("EKYC_AI_SIMULATED_LATENCY_MS", "0")

import pytest
from fastapi.testclient import TestClient
from PIL import Image, ImageDraw

from main import app

client = TestClient(app)


def _image(brightness: int = 140, pattern: bool = True, size=(640, 400)) -> dict:
    img = Image.new("RGB", size, (brightness, brightness, brightness))
    if pattern:
        draw = ImageDraw.Draw(img)
        for i in range(0, size[0], 40):
            draw.rectangle([i, 40, i + 20, size[1] - 40], fill=(20, 40, 90))
    buf = io.BytesIO()
    img.save(buf, format="JPEG")
    return {"contentBase64": base64.b64encode(buf.getvalue()).decode(), "contentType": "image/jpeg"}


def test_health():
    r = client.get("/health")
    assert r.status_code == 200
    assert r.json()["status"] == "Healthy"
    assert r.json()["mode"] == "MOCK"


def test_capabilities_lists_all_mock_modules():
    r = client.get("/api/v1/capabilities").json()
    assert {c["module"] for c in r} == {
        "document_detection", "document_classification", "ocr", "mrz", "qr_barcode",
        "fraud_detection", "face_detection", "face_matching", "liveness", "document_analysis"}
    # Under the mock OCR engine (tests/conftest.py) every module, including document analysis, is a mock.
    assert all(c["isMock"] for c in r)


def test_ocr_contract_matches_specification():
    r = client.post("/api/v1/document/ocr", json={"image": _image(), "documentTypeHint": "PAN", "side": "FRONT"})
    assert r.status_code == 200
    body = r.json()
    assert body["documentType"] == "PAN"
    assert body["status"] == "SIMULATED"
    assert body["isMock"] is True
    assert {"name", "documentNumber", "dateOfBirth"} <= body["extractedData"].keys()
    assert all(0 <= v <= 1 for v in body["confidence"].values())


def test_ocr_is_deterministic_for_same_image():
    payload = {"image": _image(), "documentTypeHint": "AADHAAR"}
    a = client.post("/api/v1/document/ocr", json=payload).json()
    b = client.post("/api/v1/document/ocr", json=payload).json()
    assert a["extractedData"] == b["extractedData"]
    assert a["extractedData"]["documentNumber"].startswith("XXXX XXXX")


def test_dark_image_fails_in_auto_scenario():
    r = client.post("/api/v1/document/detect", json={"image": _image(brightness=5, pattern=False)}).json()
    assert r["status"] == "SIMULATED"
    assert r["documentDetected"] is False
    assert "TOO_DARK" in r["quality"]["issues"]


@pytest.mark.parametrize("scenario", ["SUCCESS", "LOW_CONFIDENCE", "FAILURE"])
def test_scenarios_control_outcome_but_a_mock_is_only_ever_simulated(scenario):
    r = client.post("/api/v1/document/classify", json={"image": _image(), "scenario": scenario}).json()
    assert r["isMock"] is True and r["status"] == "SIMULATED"
    assert (r["documentType"] == "UNKNOWN") is (scenario == "FAILURE")  # the scenario still shapes the outcome


def test_face_match_and_liveness(monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")  # the mock matcher exists only in this mode (D7)
    m = client.post("/api/v1/face/match", json={"documentImage": _image(), "selfieImage": _image(150)}).json()
    assert m["isMock"] and 0 <= m["similarity"] <= 1 and m["isMatch"] is True
    l = client.post("/api/v1/face/liveness", json={"image": _image(), "scenario": "SPOOF"}).json()
    assert l["isLive"] is False and l["method"].endswith("MOCK")


def test_passport_mrz_and_aadhaar_qr(monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")  # the mock QR reader exists only in this mode (D7)
    mrz = client.post("/api/v1/document/mrz", json={"image": _image(), "documentTypeHint": "PASSPORT"}).json()
    assert mrz["mrzDetected"] and len(mrz["lines"]) == 2 and all(len(x) == 44 for x in mrz["lines"])
    qr = client.post("/api/v1/document/qr", json={"image": _image(), "documentTypeHint": "AADHAAR", "side": "BACK"}).json()
    assert qr["codeDetected"] and qr["symbology"] == "QR_CODE"


def test_fraud_spoof_scenario_raises_risk(monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")  # the mock fraud check exists only in this mode (D7)
    r = client.post("/api/v1/document/fraud", json={"image": _image(), "scenario": "SPOOF"}).json()
    assert r["riskLevel"] == "HIGH" and r["signals"][0]["code"] == "SCREEN_REPLAY_SUSPECTED"


def test_rejects_non_image_payload():
    bogus = base64.b64encode(b"%PDF-1.4 not an image at all....").decode()
    r = client.post("/api/v1/face/detect", json={"image": {"contentBase64": bogus, "contentType": "image/jpeg"}})
    assert r.status_code == 422
    assert r.json()["error"] == "INVALID_IMAGE"


def test_validation_error_does_not_echo_body():
    r = client.post("/api/v1/face/detect", json={"image": {"contentBase64": "short"}})
    assert r.status_code == 422
    assert "short" not in r.text


def test_health_reports_quality_implementation_and_config_version():
    """Phase 2.6: the shadow comparison needs the assessment version; it is additive and does not change the detect contract."""
    body = client.get("/health").json()
    assert body["quality"]["implementation"] == "quality-v1"
    assert body["quality"]["configVersion"] == "b35-245-c10-r320x240"
    # the original fields are untouched
    assert {"status", "service", "version", "mode", "ocr"} <= set(body)
