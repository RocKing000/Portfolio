"""POST /api/v1/document/analyze contract, errors, readiness, concurrency and log hygiene (mock engine)."""
from __future__ import annotations

from tests.logscan import emitted_text

import base64
import json
import threading
import time

import pytest
from fastapi.testclient import TestClient

from main import app
from modules.catalogue import load_catalogue
from modules.ocr.engines import MockOcrEngine
from modules.ocr.service import OcrService, get_ocr_service, set_ocr_service
from modules.ocr.synthetic import TEST_AADHAAR, TEST_PAN
from tests.fixtures.synthetic_cards import card_bytes

client = TestClient(app)


def b64(raw: bytes) -> dict:
    return {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}


CARD = card_bytes("PAN")


def body(hint="PAN", sides=("FRONT",), **extra) -> dict:
    return {"documentTypeHint": hint, "images": [{"side": s, "image": b64(CARD)} for s in sides], **extra}


@pytest.fixture
def service():
    """A fresh mock-engine service per test; the process-wide one is restored afterwards."""
    original = get_ocr_service()
    svc = OcrService(MockOcrEngine(), load_catalogue(), max_concurrency=2, timeout=5, queue_timeout=1)
    set_ocr_service(svc)
    yield svc
    set_ocr_service(original)


def test_contract(service):
    r = client.post("/api/v1/document/analyze", json=body())
    assert r.status_code == 200
    j = r.json()
    assert j["schemaVersion"] == "ocr-result/1.2" and j["catalogueVersion"].startswith("IND-DOCS-")
    assert j["isMock"] is True and j["provider"] == "mock" and j["engine"]["name"] == "mock"
    assert j["documentType"] == "PAN" and j["recommendedAction"] == "MANUAL_REVIEW" and j["status"] == "SIMULATED"
    assert j["reviewReasons"] == ["PAN_STRUCTURE_NOT_ESTABLISHED"]
    assert j["primaryIdentifierField"] == "panNumber"
    f = {x["name"]: x for x in j["fields"]}
    assert {"ocrConfidence", "extractionConfidence", "band", "validationStatus", "required", "sensitivity"} <= f["panNumber"].keys()
    assert f["panNumber"]["sensitivity"] == "PRIMARY_IDENTIFIER"
    assert set(j["timings"]) == {"preprocessMs", "ocrMs", "extractionMs", "totalMs"}
    assert j["sides"][0]["side"] == "FRONT" and "quality" in j["sides"][0]


def test_response_contains_no_raw_ocr_text(service):
    j = client.post("/api/v1/document/analyze", json=body()).json()
    text = json.dumps(j)
    assert "INCOME TAX DEPARTMENT" not in text and "Permanent Account Number Card" not in text


def test_aadhaar_response_never_contains_the_full_number(service):
    class FullAadhaar(MockOcrEngine):
        def recognise(self, image, **kw):
            from modules.ocr.synthetic import document_lines
            from modules.ocr.engines import OcrLine, OcrOutput
            t = document_lines("AADHAAR", aadhaar_masked=False)
            return OcrOutput([OcrLine(x, 0.97, 40, 40 + i * 50, 400, 80 + i * 50) for i, x in enumerate(t)], 1)

    service.engine = FullAadhaar()
    j = client.post("/api/v1/document/analyze", json=body("AADHAAR")).json()
    text = json.dumps(j)
    assert TEST_AADHAAR not in text and TEST_AADHAAR[:8] not in text
    assert "FULL_AADHAAR_VISIBLE" in j["reviewReasons"] and j["recommendedAction"] == "MANUAL_REVIEW"


def test_front_and_back(service):
    j = client.post("/api/v1/document/analyze", json=body("VOTER_ID", sides=("BACK", "FRONT"))).json()
    assert [s["side"] for s in j["sides"]] == ["FRONT", "BACK"]  # front is always processed first
    assert {x["name"]: x for x in j["fields"]}["address"]["side"] == "BACK"


@pytest.mark.parametrize("payload,status,error", [
    (lambda: body(sides=("FRONT", "FRONT")), 422, "INVALID_IMAGE"),
    (lambda: {"images": [{"side": "FRONT", "image": {"contentBase64": "!!!!notbase64!!!!", "contentType": "image/jpeg"}}]}, 422, "INVALID_IMAGE"),
    (lambda: {"images": []}, 422, "VALIDATION_ERROR"),
    (lambda: {"images": [{"side": "FRONT", "image": b64(b"GIF89a" + b"0" * 64)}]}, 422, "INVALID_IMAGE"),
])
def test_invalid_requests(service, payload, status, error):
    r = client.post("/api/v1/document/analyze", json=payload())
    assert r.status_code == status and r.json()["error"] == error
    assert "contentBase64" not in r.text  # request content is never echoed


def test_oversized_body_is_refused_before_parsing(service):
    r = client.post("/api/v1/document/analyze", content=b"{}", headers={"content-length": str(50 * 1024 * 1024),
                                                                         "content-type": "application/json"})
    assert r.status_code == 413


def test_not_ready_and_failed_engine_return_503(service):
    class Slow(MockOcrEngine):
        error = None

        @property
        def ready(self):
            return False

    service.engine = Slow()
    r = client.post("/api/v1/document/analyze", json=body())
    assert r.status_code == 503 and r.json()["error"] == "OCR_NOT_READY" and r.headers["retry-after"] == "5"
    assert client.get("/api/v1/ocr/readiness").status_code == 503
    Slow.error = "OCR model files missing"
    r = client.post("/api/v1/document/analyze", json=body())
    assert r.json()["error"] == "OCR_ENGINE_FAILED"
    assert client.get("/health").json()["ocr"]["state"] == "FAILED"


def test_readiness_and_health_report_engine(service):
    r = client.get("/api/v1/ocr/readiness")
    assert r.status_code == 200
    j = r.json()
    assert j["state"] == "READY" and j["engine"] == "mock" and j["isMock"] is True
    assert j["schemaVersion"] == "ocr-result/1.2" and j["maxConcurrency"] == 2
    h = client.get("/health").json()
    assert h["status"] == "Healthy" and h["ocr"]["engine"] == "mock"


class _Blocking(MockOcrEngine):
    def __init__(self, delay: float):
        super().__init__()
        self.delay, self.active, self.peak, self.lock = delay, 0, 0, threading.Lock()

    def recognise(self, image, **kw):
        with self.lock:
            self.active += 1
            self.peak = max(self.peak, self.active)
        time.sleep(self.delay)
        with self.lock:
            self.active -= 1
        return super().recognise(image, **kw)


def test_concurrency_is_bounded_and_excess_requests_get_busy():
    original = get_ocr_service()
    eng = _Blocking(1.0)
    set_ocr_service(OcrService(eng, load_catalogue(), max_concurrency=1, timeout=5, queue_timeout=0.2))
    try:
        results = []
        threads = [threading.Thread(target=lambda: results.append(client.post("/api/v1/document/analyze", json=body())))
                   for _ in range(3)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        codes = sorted(r.status_code for r in results)
        assert codes.count(200) >= 1 and 503 in codes
        assert all(r.json()["error"] == "OCR_BUSY" for r in results if r.status_code == 503)
        assert eng.peak == 1
    finally:
        set_ocr_service(original)


def test_timeout_returns_504_and_slot_is_held_until_work_finishes():
    original = get_ocr_service()
    eng = _Blocking(1.5)
    svc = OcrService(eng, load_catalogue(), max_concurrency=1, timeout=0.3, queue_timeout=0.1)
    set_ocr_service(svc)
    try:
        # One persistent event loop (as under uvicorn): a per-request loop would wait for the worker on close.
        with TestClient(app) as c:
            r = c.post("/api/v1/document/analyze", json=body())
            assert r.status_code == 504 and r.json()["error"] == "OCR_TIMEOUT"
            # the timed-out worker still runs, so its slot is still taken
            assert c.post("/api/v1/document/analyze", json=body()).json()["error"] == "OCR_BUSY"
            time.sleep(1.6)
            eng.delay = 0.0
            assert c.post("/api/v1/document/analyze", json=body()).status_code == 200
        assert eng.peak == 1
    finally:
        set_ocr_service(original)


def test_logs_contain_no_values_or_image_data(service, caplog):
    caplog.set_level("DEBUG")
    client.post("/api/v1/document/analyze", json=body())
    client.post("/api/v1/document/analyze", json=body("AADHAAR"))
    client.post("/api/v1/document/analyze", json={"images": [{"side": "FRONT", "image": b64(b"GIF89a" + b"0" * 64)}]})
    text = emitted_text(caplog.records)
    for secret in (TEST_PAN, TEST_AADHAAR[-4:], "SAMPLE PERSON", "SAMPLE PARENT", "1990", base64.b64encode(CARD)[:40].decode()):
        assert secret not in text
    assert "analyze completed" in text


def test_document_types_catalogue_is_read_only_summary(service):
    j = client.get("/api/v1/document/types").json()
    assert j["version"].startswith("IND-DOCS-") and {d["id"] for d in j["documents"]} == {
        "AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID"}
    pan = next(d for d in j["documents"] if d["id"] == "PAN")
    assert pan["primaryIdentifier"] == "panNumber" and "regex" not in str(j)
    assert client.post("/api/v1/document/types", json={}).status_code == 405


def test_full_text_is_returned_only_on_request_and_with_a_masked_form(service):
    """Contract 1.2: no recognised text unless includeText is set."""
    assert client.post("/api/v1/document/analyze", json=body()).json()["pages"] == []
    j = client.post("/api/v1/document/analyze", json=body(includeText=True)).json()
    lines = j["pages"][0]["lines"]
    assert j["registryVersion"].startswith("OCR-REG-") and [x["order"] for x in lines] == list(range(len(lines)))
    number = next(x for x in lines if x["text"] == TEST_PAN)
    assert number["maskedText"] != TEST_PAN and number["maskedText"].endswith(TEST_PAN[-4:]) and len(number["box"]) == 4
    pan = next(f for f in j["fields"] if f["name"] == "panNumber")
    assert (pan["canonicalKey"], pan["status"], pan["source"]) == ("identity.pan_number", "USABLE", "OCR")
