"""Automatic-capture frame check: synthetic, fictitious documents only."""
import base64
import io
from types import SimpleNamespace

import pytest
from fastapi.testclient import TestClient
from PIL import Image, ImageDraw, ImageFilter

from main import app
from modules.capture_check import check_document, check_selfie
from modules.ocr.engines import RapidOcrEngine, check_rapidocr_models
from modules.ocr.service import get_ocr_service
from tests.fixtures.synthetic_cards import card_bytes, card_image

real_ocr = pytest.mark.skipif(not all(check_rapidocr_models().values()), reason="OCR model files not installed")


def jpeg(img: Image.Image) -> bytes:
    out = io.BytesIO()
    img.convert("RGB").save(out, "JPEG", quality=92)
    return out.getvalue()


@pytest.fixture(scope="module")
def engine():
    e = RapidOcrEngine(threads=4, pool_size=1)
    e.initialise()
    assert e.ready, e.error
    return e


@pytest.fixture(scope="module")
def catalogue():
    return get_ocr_service().catalogue


def check(engine, catalogue, raw, expected, primary=True):
    return check_document(raw, engine, catalogue, expected_type=expected, primary_side=primary)


@real_ocr
@pytest.mark.parametrize("doc,side,primary", [("PAN", "FRONT", True), ("AADHAAR", "FRONT", True), ("AADHAAR", "BACK", False),
                                              ("PASSPORT", "FRONT", True), ("PASSPORT", "BACK", False)])
def test_a_clear_expected_page_is_ready(engine, catalogue, doc, side, primary):
    result = check(engine, catalogue, card_bytes(doc, side), doc, primary)
    assert result.ready, result.issues


@real_ocr
def test_the_wrong_document_is_refused(engine, catalogue):
    result = check(engine, catalogue, card_bytes("PAN"), "PASSPORT")
    assert not result.ready and result.issues == ["WRONG_DOCUMENT"] and result.detected_type == "PAN"


@real_ocr
def test_the_passport_photo_page_is_not_accepted_as_the_address_page(engine, catalogue):
    result = check(engine, catalogue, card_bytes("PASSPORT", "FRONT"), "PASSPORT", primary=False)
    assert result.issues == ["SAME_PAGE_AS_BEFORE"]


@real_ocr
@pytest.mark.parametrize("doc", ["AADHAAR", "DRIVING_LICENSE", "VOTER_ID"])
def test_the_front_shown_again_is_not_accepted_as_the_back(engine, catalogue, doc):
    assert check(engine, catalogue, card_bytes(doc, "FRONT"), doc, primary=False).issues == ["SAME_PAGE_AS_BEFORE"]
    assert check(engine, catalogue, card_bytes(doc, "BACK"), doc, primary=False).ready


@real_ocr
def test_the_passport_address_page_is_not_accepted_as_the_photo_page(engine, catalogue):
    assert not check(engine, catalogue, card_bytes("PASSPORT", "BACK"), "PASSPORT").ready


def blurred():
    return jpeg(card_image("PAN").filter(ImageFilter.GaussianBlur(7)))


def dark():
    return jpeg(card_image("PAN").point(lambda p: p // 8))


def blank():
    img = Image.new("RGB", (1280, 800), (40, 40, 48))
    ImageDraw.Draw(img).rectangle((200, 150, 1000, 650), fill=(190, 190, 190))
    return jpeg(img)


@pytest.mark.parametrize("make,issue", [(blurred, "BLURRY"), (dark, "TOO_DARK")])
def test_poor_quality_is_not_ready_and_says_why(catalogue, make, issue):
    # Quality is checked before any OCR, so no engine is needed.
    result = check_document(make(), None, catalogue, expected_type="PAN", primary_side=True)
    assert not result.ready and issue in result.issues


@real_ocr
def test_an_empty_card_shape_has_no_document_text(engine, catalogue):
    result = check(engine, catalogue, blank(), "PAN")
    assert not result.ready


def test_the_endpoint_returns_codes_only():
    with TestClient(app) as client:
        body = {"image": {"contentBase64": base64.b64encode(card_bytes("PAN")).decode()}, "documentType": "PAN", "primarySide": True}
        response = client.post("/api/v1/capture/check", json=body)
        assert response.status_code == 200
        assert set(response.json()) == {"ready", "issues", "detectedType"}


def test_a_frame_without_a_face_is_not_ready():
    with TestClient(app) as client:
        body = {"kind": "SELFIE", "image": {"contentBase64": base64.b64encode(blank()).decode()}}
        response = client.post("/api/v1/capture/check", json=body)
        if response.status_code == 503:
            pytest.skip("face detector model not installed")
        assert response.json() == {"ready": False, "issues": ["NO_FACE"], "detectedType": None}


@pytest.mark.parametrize("level, extra", [(10, ["TOO_DARK"]), (128, []), (250, ["OVEREXPOSED"])])
def test_a_selfie_with_no_face_still_names_a_dark_or_washed_out_picture(level, extra):
    class NoFace:
        def analyse(self, image):
            return SimpleNamespace(issues=["NO_FACE"])

    assert check_selfie(Image.new("RGB", (640, 480), (level,) * 3), NoFace()).issues == ["NO_FACE", *extra]
