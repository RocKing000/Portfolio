"""Decision D7: outside a synthetic test environment a mock provider never answers."""
import pytest
from fastapi.testclient import TestClient

from main import app
from modules.registry import get_providers
from tests.test_api import _image

client = TestClient(app)

# Detection and classification have real local providers since WS2 (test_ws2_capture.py covers them and their UNAVAILABLE states).
PATHS = ["/api/v1/document/ocr", "/api/v1/document/mrz",
         "/api/v1/document/qr", "/api/v1/document/fraud", "/api/v1/face/liveness"]


@pytest.fixture
def real_environment(monkeypatch):
    monkeypatch.delenv("EKYC_SYNTHETIC_TEST_MODE", raising=False)
    get_providers.cache_clear()
    yield
    get_providers.cache_clear()


@pytest.mark.parametrize("path", PATHS)
def test_without_test_mode_the_answer_is_unavailable(real_environment, path):
    body = client.post(path, json={"image": _image()}).json()
    assert (body["status"], body["isMock"], body["provider"]) == ("UNAVAILABLE", False, "none")
    assert not body.get("documentDetected") and not body.get("isLive") and not body.get("extractedData")
