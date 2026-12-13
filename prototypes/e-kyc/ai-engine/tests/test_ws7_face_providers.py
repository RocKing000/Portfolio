"""Mock face providers exist only in synthetic test mode, and the real comparison has no number without a model (WS7)."""
from __future__ import annotations

import base64

import pytest
from fastapi.testclient import TestClient

from main import app
from modules.face_match.embedder import get_embedder
from tests.fixtures.synthetic_faces import face_jpeg

client = TestClient(app)
IMAGE = {"contentBase64": base64.b64encode(face_jpeg()).decode(), "contentType": "image/jpeg"}
MATCH = ("/api/v1/face/match", {"documentImage": IMAGE, "selfieImage": IMAGE}, "FACE_MATCH_UNAVAILABLE")
DETECT = ("/api/v1/face/detect", {"image": IMAGE}, "FACE_DETECTION_UNAVAILABLE")


@pytest.mark.parametrize("path, body, code", [MATCH, DETECT])
@pytest.mark.parametrize("mode", [None, "", "false", "1", "yes"])
def test_a_mock_face_provider_is_unavailable_outside_synthetic_test_mode(monkeypatch, mode, path, body, code):
    monkeypatch.delenv("EKYC_SYNTHETIC_TEST_MODE", raising=False)
    if mode is not None:
        monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", mode)
    r = client.post(path, json=body)
    assert r.status_code == 503 and r.json()["error"] == code
    assert not {"similarity", "isMatch", "faces"} & set(r.json())


@pytest.mark.parametrize("path, body", [MATCH[:2], DETECT[:2]])
def test_in_synthetic_test_mode_the_answer_is_marked_simulated(monkeypatch, path, body):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")
    b = client.post(path, json=body).json()
    assert b["status"] == "SIMULATED" and b["isMock"] is True


def test_synthetic_test_mode_does_not_give_the_real_comparison_a_model(monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")
    assert get_embedder()[1].available is False
    b = client.post("/api/v1/facematch/assess", json={"documentPages": [IMAGE], "selfie": IMAGE}).json()
    assert b["similarity"] is None and b["embedder"]["available"] is False
