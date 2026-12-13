"""QR and fraud honesty (decisions D7, D8): a decode is not a verification, and a mock is never a pass."""
import base64

import cv2
import numpy as np
import pytest
from fastapi.testclient import TestClient

from main import app
from modules.qr_barcode.provider import OpenCvQrBarcodeProvider
from tests.fixtures.synthetic_cards import card_bytes
from tests.test_qr_provider import _qr_card, _request

client = TestClient(app)


def _post(path: str, scenario: str = "SUCCESS") -> dict:
    image = {"contentBase64": base64.b64encode(card_bytes("AADHAAR")).decode(), "contentType": "image/jpeg"}
    r = client.post(path, json={"image": image, "scenario": scenario, "documentType": "AADHAAR", "side": "BACK"})
    assert r.status_code == 200
    return r.json()


@pytest.mark.parametrize("scenario", ["SUCCESS", "SPOOF"])
def test_without_synthetic_test_mode_there_is_no_fraud_or_qr_answer(monkeypatch, scenario):
    monkeypatch.delenv("EKYC_SYNTHETIC_TEST_MODE", raising=False)
    fraud = _post("/api/v1/document/fraud", scenario)
    assert (fraud["status"], fraud["riskLevel"], fraud["isMock"], fraud["provider"]) == ("UNAVAILABLE", "UNKNOWN", False, "none")
    assert fraud["signals"] == []
    qr = _post("/api/v1/document/qr", scenario)
    assert (qr["status"], qr["codeDetected"], qr["payload"], qr["provider"]) == ("UNAVAILABLE", False, {}, "none")


@pytest.mark.parametrize("scenario", ["SUCCESS", "SPOOF", "FAILURE", "LOW_CONFIDENCE"])
def test_mock_output_is_only_ever_simulated(monkeypatch, scenario):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")
    for path in ("/api/v1/document/fraud", "/api/v1/document/qr"):
        body = _post(path, scenario)
        assert body["status"] == "SIMULATED" and body["isMock"] is True
    qr = _post("/api/v1/document/qr", scenario)
    assert "signatureValid" not in qr["payload"]
    assert not qr["codeDetected"] or qr["payload"]["verification"] == "NOT_VERIFIED"


def test_a_decoded_code_is_a_real_but_unverified_reading():
    r = OpenCvQrBarcodeProvider().read(_request(_qr_card()))
    assert r.code_detected and not r.is_mock and r.provider == "opencv"
    assert r.status.value == "UNAVAILABLE" and r.warnings == ["QR_DECODED_NOT_VERIFIED"]


def test_no_code_is_not_reported_as_simulated():
    r = OpenCvQrBarcodeProvider().read(_request(np.full((420, 640, 3), 235, np.uint8)))
    assert not r.code_detected and not r.is_mock and r.status.value == "SUCCESS"
