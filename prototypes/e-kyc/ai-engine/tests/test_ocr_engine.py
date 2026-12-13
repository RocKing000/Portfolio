"""Real OCR engine (RapidOCR, local ONNX models) on synthetic cards.

Slow (a few seconds per image on CPU); marked ``ocr``. Run only these with:  pytest -m ocr
Skipped automatically when the OCR packages or model files are not installed (run the setup step).
"""
from __future__ import annotations

import base64
import json
import os
import tempfile
from dataclasses import asdict

import pytest

from tests.logscan import emitted_text

rapidocr = pytest.importorskip("rapidocr")

from fastapi.testclient import TestClient  # noqa: E402

from modules.catalogue import load_catalogue  # noqa: E402
from modules.ocr import engines  # noqa: E402
from modules.ocr.engines import RapidOcrEngine, check_rapidocr_models  # noqa: E402
from modules.ocr.pipeline import MANUAL_REVIEW, PROCEED, RETRY, SideInput, analyse  # noqa: E402
from modules.ocr.synthetic import TEST_AADHAAR, TEST_PAN  # noqa: E402
from tests.fixtures.expected import EXPECTED, EXPECTED_BACK, normalise  # noqa: E402
from tests.fixtures.synthetic_cards import VARIANTS, card_bytes  # noqa: E402

pytestmark = [pytest.mark.ocr,
              pytest.mark.skipif(not all(check_rapidocr_models().values()), reason="OCR model files not installed")]

CAT = load_catalogue()
TYPES = list(EXPECTED)


@pytest.fixture(scope="module")
def engine():
    e = RapidOcrEngine(threads=4, pool_size=1)
    e.initialise()
    assert e.ready, e.error
    return e


def run(engine, doc, side="FRONT", variant="clean", back=False, **kw):
    sides = [SideInput("FRONT", card_bytes(doc, "FRONT", variant, **kw))]
    if back:
        sides.append(SideInput("BACK", card_bytes(doc, "BACK", variant, **kw)))
    return analyse(sides, engine, CAT, hint=doc)


def fields(r):
    return {f.name: f for f in r.fields}


# engine lifecycle
def test_engine_initialises_without_any_download(monkeypatch):
    from rapidocr.utils import download_file

    def forbidden(*a, **k):
        raise AssertionError("model download attempted")

    monkeypatch.setattr(download_file.DownloadFile, "run", classmethod(forbidden))
    e = RapidOcrEngine(threads=2, pool_size=1)
    e.initialise()
    assert e.ready and e.error is None


def test_missing_model_files_fail_initialisation_cleanly(monkeypatch, tmp_path):
    monkeypatch.setattr(engines, "rapidocr_model_dir", lambda: tmp_path)
    e = RapidOcrEngine(pool_size=1)
    e.initialise()
    assert not e.ready and "missing" in e.error and "setup" in e.error.lower()
    with pytest.raises(engines.EngineNotReady):
        e.recognise(None)


# the five document types
@pytest.mark.parametrize("doc", TYPES)
def test_clean_front_extracts_every_expected_field(engine, doc):
    r = run(engine, doc, back=doc == "PASSPORT")  # a passport needs its address page as well
    got = fields(r)
    # These three are always held for a person; the other two have nothing known to hold them.
    held = {"PAN": ["PAN_STRUCTURE_NOT_ESTABLISHED"], "AADHAAR": ["AADHAAR_BACK_NOT_PROVIDED"],
            "PASSPORT": ["ADDRESS_PAGE_LINK_UNAVAILABLE"]}.get(doc, [])
    assert r.document_type == doc and r.recommended_action == (MANUAL_REVIEW if held else PROCEED), (r.warnings, r.retry_reasons)
    assert r.review_reasons == held
    for name, expected in EXPECTED[doc].items():
        assert normalise(got[name].value) == normalise(expected), name
        assert got[name].band == "HIGH"


@pytest.mark.parametrize("doc", list(EXPECTED_BACK))
def test_back_side_fields(engine, doc):
    r = run(engine, doc, back=True)
    got = fields(r)
    for name, expected in EXPECTED_BACK[doc].items():
        assert normalise(got[name].value) == normalise(expected), name
        assert got[name].side == "BACK"


def test_full_aadhaar_card_is_masked_flagged_and_never_returned(engine):
    r = run(engine, "AADHAAR", aadhaar_masked=False)
    got = fields(r)
    assert got["aadhaarNumber"].value == "XXXXXXXX" + TEST_AADHAAR[-4:]
    assert got["aadhaarNumber"].validation_code == "AADHAAR_VERHOEFF_OK"
    assert got["aadhaarFormat"].value == "FULL_NUMBER_VISIBLE"
    assert r.recommended_action == MANUAL_REVIEW and "FULL_AADHAAR_VISIBLE" in r.review_reasons
    blob = json.dumps(asdict(r))
    assert TEST_AADHAAR not in blob and TEST_AADHAAR[:8] not in blob


def test_virtual_id_on_card_is_ignored(engine):
    r = run(engine, "AADHAAR", with_vid=True)
    assert "VID_IGNORED" in r.warnings
    assert fields(r)["aadhaarNumber"].value == "XXXXXXXX" + TEST_AADHAAR[-4:]


def test_expired_passport_goes_to_review(engine):
    r = run(engine, "PASSPORT", expired=True)
    assert "DOCUMENT_EXPIRED" in r.review_reasons and r.recommended_action == MANUAL_REVIEW


def test_expired_driving_licence_is_rejected_as_expired(engine):
    """R1, real engine: an established past validity date rejects the licence (not a recapture)."""
    from datetime import date

    r = analyse([SideInput("FRONT", card_bytes("DRIVING_LICENSE", dl_valid_till="04/12/2026"))], engine, CAT,
                hint="DRIVING_LICENSE", today=date(2026, 12, 5))
    assert fields(r)["validTill"].value == "2026-12-04" and fields(r)["validTill"].band == "HIGH"
    assert r.recommended_action == "REJECT" and r.reject_reasons == ["DOCUMENT_EXPIRED"]
    assert r.expiry["status"] == "EXPIRED"
    same_day = analyse([SideInput("FRONT", card_bytes("DRIVING_LICENSE", dl_valid_till="05/12/2026"))], engine, CAT,
                       hint="DRIVING_LICENSE", today=date(2026, 12, 5))
    assert same_day.expiry["status"] == "VALID" and same_day.recommended_action == PROCEED


@pytest.mark.parametrize("variant", [v for v in VARIANTS if v != "clean"])
def test_degraded_valid_licence_is_never_reported_as_expired(engine, variant):
    """R1: OCR failure is never confused with expiry. A licence valid until 2039, however degraded the image, is
    never REJECTed, and only PROCEEDs with an established VALID expiry."""
    r = run(engine, "DRIVING_LICENSE", variant=variant)
    assert r.recommended_action != "REJECT" and not r.reject_reasons and "DOCUMENT_EXPIRED" not in r.warnings
    if r.document_type == "DRIVING_LICENSE":
        assert r.expiry["status"] in ("VALID", "UNRESOLVED")
        if r.recommended_action == PROCEED:
            assert r.expiry["status"] == "VALID"
        if r.expiry["status"] == "UNRESOLVED":
            assert r.recommended_action in (RETRY, MANUAL_REVIEW)


def test_unsupported_document_requests_retry(engine):
    r = analyse([SideInput("FRONT", card_bytes("OTHER"))], engine, CAT, hint="PAN")
    assert r.document_type is None and r.recommended_action == RETRY and "UNSUPPORTED_DOCUMENT" in r.retry_reasons


# degraded images
@pytest.mark.parametrize("variant", [v for v in VARIANTS if v != "clean"])
@pytest.mark.parametrize("doc", TYPES)
def test_degraded_images_never_proceed_with_a_wrong_value(engine, doc, variant):
    """Safety property: whatever the image quality, a PROCEED result carries only correct values.

    Misreads must surface as RETRY (missing / low confidence / invalid) or MANUAL_REVIEW (medium confidence,
    MRZ mismatch, glare), never as an accepted wrong value."""
    r = run(engine, doc, variant=variant)
    assert r.document_type in (doc, None)
    if r.recommended_action == PROCEED:
        got = fields(r)
        wrong = [n for n, e in EXPECTED[doc].items() if got[n].value and normalise(got[n].value) != normalise(e)]
        assert not wrong, f"{doc}/{variant} proceeded with wrong {wrong}"


# API, files, logs
def test_analyze_endpoint_with_real_engine(engine):
    from main import app
    from modules.ocr.service import OcrService, get_ocr_service, set_ocr_service

    original = get_ocr_service()
    set_ocr_service(OcrService(engine, CAT, max_concurrency=1, timeout=60, queue_timeout=5))
    try:
        raw = card_bytes("PAN")
        r = TestClient(app).post("/api/v1/document/analyze", json={
            "documentTypeHint": "PAN",
            "images": [{"side": "FRONT", "image": {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}}]})
        assert r.status_code == 200
        j = r.json()
        assert j["isMock"] is False and j["engine"]["name"] == "rapidocr" and j["recommendedAction"] == "MANUAL_REVIEW" and j["reviewReasons"] == ["PAN_STRUCTURE_NOT_ESTABLISHED"]
        assert {f["name"]: f for f in j["fields"]}["panNumber"]["value"] == TEST_PAN
    finally:
        set_ocr_service(original)


def test_real_ocr_writes_no_temp_files_and_logs_no_values(engine, caplog):
    caplog.set_level("DEBUG")
    tmp = tempfile.gettempdir()
    before = set(os.listdir(tmp))
    run(engine, "PAN")
    run(engine, "AADHAAR", aadhaar_masked=False)
    assert set(os.listdir(tmp)) - before == set()
    text = emitted_text(caplog.records)
    for secret in (TEST_PAN, TEST_AADHAAR, TEST_AADHAAR[-4:], "SAMPLE PERSON", "INCOME TAX"):
        assert secret not in text
