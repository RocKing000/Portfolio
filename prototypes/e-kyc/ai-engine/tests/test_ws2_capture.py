"""WS2: real document detection and OCR-based classification, and upload limits.

Every image here is generated in code and visibly synthetic ("SAMPLE PERSON"). The results show that the code behaves as
written; they say nothing about how it performs on real captures, and nothing here proves a physical camera was used.
"""
from __future__ import annotations

import base64
import io
import struct
import zlib

import pytest
from fastapi.testclient import TestClient
from PIL import Image, ImageDraw, ImageFilter

from app.common.imaging import InvalidImageError, decode_image
from app.schemas.contracts import DocumentImageRequest, ImagePayload
from main import app
from modules.catalogue import load_catalogue
from modules.document_classification.provider import OcrDocumentClassificationProvider, identify_page
from modules.document_detection.provider import OpenCvDocumentDetectionProvider
from modules.image_preprocessing.preprocess import ImageRejected
from modules.ocr.engines import RapidOcrEngine, check_rapidocr_models
from modules.ocr.service import OcrService, set_ocr_service
from modules.ocr.synthetic import document_lines
from modules.registry import get_providers
from tests.fixtures.synthetic_cards import card_bytes, card_image

real_ocr = pytest.mark.skipif(not all(check_rapidocr_models().values()), reason="OCR model files not installed")


def jpeg(img: Image.Image) -> bytes:
    out = io.BytesIO()
    img.convert("RGB").save(out, "JPEG", quality=92)
    return out.getvalue()


def payload(raw: bytes) -> dict:
    return {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}


def request(raw: bytes, **kw) -> DocumentImageRequest:
    return DocumentImageRequest(image=ImagePayload(**payload(raw)), **kw)


def detect(img_or_raw):
    raw = img_or_raw if isinstance(img_or_raw, bytes) else jpeg(img_or_raw)
    return OpenCvDocumentDetectionProvider().detect(request(raw))


def card_at_edge() -> Image.Image:
    card = card_image("PAN").crop((140, 115, 1140, 745))
    canvas = Image.new("RGB", (1280, 860), (70, 62, 55))
    canvas.paste(card, (5, 100))
    return canvas


# detection
def test_a_good_page_is_detected_with_its_outline_and_is_never_marked_mock():
    r = detect(card_bytes("PAN"))
    assert (r.status.value, r.document_detected, r.is_mock, r.provider) == ("SUCCESS", True, False, "opencv")
    assert len(r.corners) == 4 and r.quality.is_acceptable and r.quality.issues == []


def test_a_wrong_page_is_still_only_a_detected_outline():
    """Detection claims an outline, not an identity document: a receipt has one too."""
    assert detect(card_bytes("OTHER")).document_detected


@pytest.mark.parametrize("make,issue", [
    (lambda: card_image("PAN").filter(ImageFilter.GaussianBlur(5)), "BLURRY"),
    (lambda: card_image("PAN", variant="glare"), "GLARE"),
    (lambda: card_image("PAN").point(lambda p: p // 8), "TOO_DARK"),
    (lambda: card_image("PAN", variant="lowres"), "LOW_RESOLUTION"),
    (card_at_edge, "CUT_OFF"),
])
def test_quality_problems_are_named_and_never_succeed(make, issue):
    r = detect(make())
    assert issue in r.quality.issues and f"QUALITY_{issue}" in r.warnings
    assert r.status.value != "SUCCESS" and not r.quality.is_acceptable


@pytest.mark.parametrize("image", [
    card_image("PAN").crop((0, 0, 800, 860)),                      # cut through the card
    Image.open(io.BytesIO(card_bytes("PAN"))).crop((140, 115, 1140, 745)),  # card fills the frame
])
def test_without_an_outline_the_answer_is_could_not_tell_not_no_document(image):
    r = detect(image)
    assert (r.status.value, r.document_detected, r.corners) == ("FAILED", False, [])
    assert "BOUNDARY_NOT_FOUND" in r.quality.issues


def test_a_frame_with_nothing_in_it_is_no_document():
    r = detect(Image.new("RGB", (1280, 860), (120, 120, 120)))
    assert (r.status.value, r.document_detected) == ("LOW_CONFIDENCE", False)
    assert "NOTHING_VISIBLE" in r.quality.issues


def test_the_hint_and_scenario_do_not_change_what_was_measured():
    blank = jpeg(Image.new("RGB", (1280, 860), (120, 120, 120)))
    r = OpenCvDocumentDetectionProvider().detect(request(blank, scenario="SUCCESS", document_type_hint="PAN"))
    assert not r.document_detected


# upload limits
def huge_png(width: int = 9000, height: int = 9000) -> bytes:
    """A tiny file that declares a huge picture (decompression bomb); only the header is ever read."""
    def chunk(kind: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(b"\0" * 64)) + chunk(b"IEND", b"")


@pytest.mark.parametrize("side", [9000, 20000])
def test_too_many_pixels_is_refused_before_decoding_by_both_decoders(side):
    with pytest.raises(InvalidImageError):
        decode_image(ImagePayload(**payload(huge_png(side, side))))
    with pytest.raises(ImageRejected) as e:
        detect(huge_png(side, side))
    assert e.value.code in ("IMAGE_DIMENSIONS_TOO_LARGE", "IMAGE_UNREADABLE")


@pytest.mark.parametrize("raw,code", [(b"%PDF-1.4 not an image at all....", "UNSUPPORTED_FORMAT"),
                                      (b"\xff\xd8\xff" + b"\0" * 100, "IMAGE_UNREADABLE"),
                                      (b"\xff\xd8\xff" + b"\0" * (6 * 1024 * 1024), "IMAGE_TOO_LARGE")])
def test_wrong_content_and_size_are_refused(raw, code):
    with pytest.raises(ImageRejected) as e:
        detect(raw)
    assert e.value.code == code


# registry and routes
@pytest.fixture
def real_environment(monkeypatch):
    monkeypatch.delenv("EKYC_SYNTHETIC_TEST_MODE", raising=False)
    get_providers.cache_clear()
    yield
    get_providers.cache_clear()
    set_ocr_service(None)


def test_outside_test_mode_the_real_providers_are_the_default(real_environment):
    p = get_providers()
    assert (p.document_detection.name, p.document_classification.name) == ("opencv", "ocr")


@pytest.mark.parametrize("module,path", [("DOCUMENT_DETECTION", "detect"), ("DOCUMENT_CLASSIFICATION", "classify")])
def test_selecting_mock_outside_test_mode_is_still_unavailable(real_environment, monkeypatch, module, path):
    monkeypatch.setenv(f"EKYC_PROVIDER_{module}", "mock")
    body = TestClient(app).post(f"/api/v1/document/{path}", json={"image": payload(card_bytes("PAN"))}).json()
    assert (body["status"], body["isMock"], body["provider"]) == ("UNAVAILABLE", False, "none")


def test_a_bad_upload_to_the_real_detector_is_a_422(real_environment):
    r = TestClient(app).post("/api/v1/document/detect", json={"image": payload(b"%PDF-1.4 not an image at all....")})
    assert r.status_code == 422 and r.json()["reason"] == "UNSUPPORTED_FORMAT"


def test_a_mock_ocr_engine_never_classifies_because_its_text_comes_from_the_hint(real_environment):
    # conftest runs the service with the mock OCR engine
    body = TestClient(app).post("/api/v1/document/classify",
                                json={"image": payload(card_bytes("PAN")), "documentTypeHint": "AADHAAR"}).json()
    assert (body["status"], body["documentType"], body["confidence"]) == ("UNAVAILABLE", "UNKNOWN", 0.0)
    assert body["isMock"] is False and body["warnings"] == ["OCR_ENGINE_SIMULATED"]


def test_ocr_not_ready_is_a_503_not_an_answer(real_environment):
    set_ocr_service(OcrService(RapidOcrEngine(pool_size=1), load_catalogue(), max_concurrency=1, timeout=30,
                               queue_timeout=1))  # never initialised
    r = TestClient(app).post("/api/v1/document/classify", json={"image": payload(card_bytes("PAN"))})
    assert r.status_code == 503 and r.json()["error"] == "OCR_NOT_READY"


# classification
def test_pages_are_told_apart_only_when_the_text_allows():
    page = lambda doc, side: identify_page(doc, document_lines(doc, side=side))[0]
    assert page("AADHAAR", "FRONT") == "AADHAAR_FRONT" and page("AADHAAR", "BACK") == "AADHAAR_BACK"
    assert page("PASSPORT", "FRONT") == "PASSPORT_INFO" and page("PASSPORT", "BACK") == "PASSPORT_ADDRESS"
    assert identify_page("AADHAAR", document_lines("AADHAAR") + ["Address:"]) == (None, None)  # both on one sheet
    assert identify_page("PAN", document_lines("PAN")) == (None, None)


@pytest.fixture(scope="module")
def engine():
    e = RapidOcrEngine(threads=4, pool_size=1)
    e.initialise()
    assert e.ready, e.error
    return e


@pytest.fixture
def real_service(engine):
    set_ocr_service(OcrService(engine, load_catalogue(), max_concurrency=1, timeout=30, queue_timeout=10))
    yield
    set_ocr_service(None)


def classify_card(raw: bytes, **kw):
    return OcrDocumentClassificationProvider().classify(request(raw, **kw))


@real_ocr
@pytest.mark.parametrize("doc,side,page", [("PAN", "FRONT", "PAGE_NOT_IDENTIFIED"), ("AADHAAR", "FRONT", "PAGE_AADHAAR_FRONT"),
                                           ("AADHAAR", "BACK", "PAGE_AADHAAR_BACK"), ("PASSPORT", "FRONT", "PAGE_PASSPORT_INFO")])
def test_a_good_page_is_classified_from_its_text(real_service, doc, side, page):
    r = classify_card(card_bytes(doc, side), side=side)
    assert (r.status.value, r.document_type.value, r.side.value, r.is_mock) == ("SUCCESS", doc, side, False)
    assert page in r.warnings


@real_ocr
def test_the_wrong_document_is_named_as_read_whatever_the_hint_says(real_service):
    r = classify_card(card_bytes("PAN"), document_type_hint="PASSPORT")
    assert r.document_type.value == "PAN" and "DOCUMENT_TYPE_MISMATCH" in r.warnings


@real_ocr
def test_the_wrong_page_is_flagged(real_service):
    r = classify_card(card_bytes("AADHAAR", "BACK"), side="FRONT")
    assert (r.status.value, r.side.value) == ("LOW_CONFIDENCE", "BACK")
    assert "PAGE_DIFFERS_FROM_REQUESTED_SIDE" in r.warnings


@real_ocr
def test_the_passport_address_page_is_identified_without_claiming_an_unsure_type(real_service):
    r = classify_card(card_bytes("PASSPORT", "BACK"), side="BACK", document_type_hint="PASSPORT")
    assert (r.status.value, r.document_type.value) == ("LOW_CONFIDENCE", "UNKNOWN")
    assert "PAGE_PASSPORT_ADDRESS" in r.warnings


@real_ocr
@pytest.mark.parametrize("make", [
    lambda: card_bytes("OTHER"),
    lambda: jpeg(card_image("PAN").filter(ImageFilter.GaussianBlur(9))),
    lambda: jpeg(card_image("PAN").crop((0, 0, 330, 860))),
    lambda: jpeg(Image.new("RGB", (1280, 860), (120, 120, 120))),
], ids=["not-a-document", "blur", "cropped", "no-document"])
def test_an_unreadable_or_unrelated_picture_is_unknown_even_with_a_hint(real_service, make):
    r = classify_card(make(), document_type_hint="PAN")
    assert (r.status.value, r.document_type.value) == ("LOW_CONFIDENCE", "UNKNOWN")


@real_ocr
@pytest.mark.parametrize("make", [lambda: card_image("PAN").point(lambda p: p // 8),
                                  lambda: card_image("PAN", variant="glare")], ids=["low-light", "glare"])
def test_low_light_and_glare_give_the_printed_type_or_unknown_never_the_hint(real_service, make):
    """Classification is about what the text says; the quality problem itself is reported by detection."""
    r = classify_card(jpeg(make()), document_type_hint="PASSPORT")
    assert r.document_type.value in ("PAN", "UNKNOWN")


@real_ocr
def test_the_route_runs_the_real_classifier(real_environment, real_service):
    body = TestClient(app).post("/api/v1/document/classify", json={"image": payload(card_bytes("PAN"))}).json()
    assert (body["status"], body["documentType"], body["provider"]) == ("SUCCESS", "PAN", "ocr")
