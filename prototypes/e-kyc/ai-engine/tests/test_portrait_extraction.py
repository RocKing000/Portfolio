"""Type-specific portrait location for Aadhaar, PAN and passport (synthetic cartoon faces only; no accuracy claim)."""
from __future__ import annotations

import base64
import io
import json
import logging
import os

os.environ.setdefault("EKYC_AI_SIMULATED_LATENCY_MS", "0")

import pytest
from fastapi.testclient import TestClient
from PIL import ImageFilter

from main import app
from modules.face_match import embedder as emb
from modules.face_match import profiles
from modules.face_match.portrait import locate_portrait
from modules.image_preprocessing.preprocess import ImageRejected
from tests.fixtures.synthetic_faces import face_jpeg
from tests.fixtures.synthetic_passport import passport_jpeg
from tests.fixtures.synthetic_portraits import PHOTO, card_jpeg, card_with_portraits

client = TestClient(app)
CARDS = ["AADHAAR", "PAN"]


@pytest.fixture(autouse=True)
def _no_embedder():
    emb.set_embedder_for_tests(None)
    yield
    emb.set_embedder_for_tests(None)


@pytest.mark.parametrize("kind", CARDS)
def test_portrait_is_found_where_the_card_type_carries_it(kind):
    o = locate_portrait(card_jpeg(kind), kind)
    assert o.portrait_found and o.issues == [] and o.profile == kind
    assert o.profile_version.startswith("portrait-profiles/1+")
    x, y, w, h = o.region
    px, _, pw, _ = PHOTO[kind]
    assert 0 <= x < 1 and 0 <= y < 1 and 0 < w < 0.5 and 0 < h < 1
    assert abs((x + w / 2) - (px + pw / 2) / 1000) < 0.08  # the recorded location is the photograph's


def test_passport_uses_its_own_profile_and_reports_the_location():
    o = locate_portrait(passport_jpeg(), "PASSPORT")
    assert o.portrait_found and o.profile == "PASSPORT" and o.region is not None and o.region[0] < 0.46


@pytest.mark.parametrize("kind", CARDS)
@pytest.mark.parametrize("deg", [90, 180, 270])
def test_rotated_cards_are_turned_upright(kind, deg):
    o = locate_portrait(card_jpeg(kind, rotate=deg), kind)
    assert o.portrait_found and o.rotation_deg != 0


@pytest.mark.parametrize("kind", CARDS)
def test_card_without_a_photograph_has_no_portrait(kind):
    o = locate_portrait(card_jpeg(kind, []), kind)
    assert not o.portrait_found and "PORTRAIT_NOT_FOUND" in o.issues
    assert o.region is None and o.sharpness is None and o.crop_bgr is None


def test_a_face_outside_the_expected_region_is_an_unsupported_layout_and_is_not_substituted():
    o = locate_portrait(card_jpeg("AADHAAR", [(390, 200, 221, 265)]), "AADHAAR")
    assert not o.portrait_found and "PORTRAIT_OUTSIDE_EXPECTED_REGION" in o.issues
    assert o.crop_bgr is None and o.region is None


def test_two_comparable_faces_are_ambiguous():
    o = locate_portrait(card_jpeg("PAN", [(700, 210, 221, 265), (60, 250, 221, 265)]), "PAN")
    assert not o.portrait_found and "MULTIPLE_FACES" in o.issues


def test_an_upright_page_of_the_wrong_shape_is_unsupported():
    o = locate_portrait(face_jpeg(width=400, height=800, scale=0.001), "AADHAAR")
    assert not o.portrait_found


def test_a_blurred_portrait_is_reported_as_poor_quality_not_as_a_clean_one():
    buf = io.BytesIO()
    card_with_portraits("PAN").filter(ImageFilter.GaussianBlur(5)).save(buf, "JPEG", quality=92)
    o = locate_portrait(buf.getvalue(), "PAN")
    assert not (o.portrait_found and o.issues == [])
    assert any(c in o.issues for c in ("BLURRY", "PORTRAIT_NOT_FOUND"))


@pytest.mark.parametrize("raw", [b"", b"not an image", card_jpeg("PAN")[:400]])
def test_corrupt_input_is_refused(raw):
    with pytest.raises(ImageRejected):
        locate_portrait(raw, "PAN")


def test_an_edited_profile_file_changes_the_reported_version_and_the_behaviour(tmp_path, monkeypatch):
    doc = json.loads(profiles._DEFAULT_PATH.read_text())
    reviewed = profiles.load(profiles._DEFAULT_PATH).version
    doc["profiles"]["PAN"]["regions"] = [{"x": [0.0, 0.1], "y": [0.0, 0.1]}]
    path = tmp_path / "edited.json"
    path.write_text(json.dumps(doc))
    edited = profiles.load(path)
    assert edited.version != reviewed
    monkeypatch.setattr("modules.face_match.portrait.current", lambda: edited)
    o = locate_portrait(card_jpeg("PAN"), "PAN")
    assert not o.portrait_found and o.profile_version == edited.version


def test_an_incomplete_profile_file_is_refused(tmp_path):
    path = tmp_path / "bad.json"
    doc = json.loads(profiles._DEFAULT_PATH.read_text())
    del doc["profiles"]["PAN"]
    path.write_text(json.dumps(doc))
    with pytest.raises(ValueError):
        profiles.load(path)


@pytest.mark.parametrize("kind", ["AADHAAR", "PAN", "PASSPORT"])
def test_the_service_answer_carries_location_and_version_and_no_face_or_similarity(kind, caplog):
    page = passport_jpeg() if kind == "PASSPORT" else card_jpeg(kind)

    def b64(raw):
        return {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}

    with caplog.at_level(logging.DEBUG):
        r = client.post("/api/v1/facematch/assess", json={"requestId": "t-p", "documentType": kind, "documentPages": [b64(page)],
                                                          "selfie": b64(face_jpeg())})
    body = r.json()
    assert r.status_code == 200 and body["similarity"] is None and body["embedder"]["available"] is False
    first = body["pages"][0]
    assert first["portraitFound"] and len(first["region"]) == 4 and first["profile"] == kind and first["profileVersion"]
    assert not any(k in first for k in ("crop", "landmarks", "embedding", "image"))
    assert b64(page)["contentBase64"][:64] not in caplog.text


# The same outcomes for all three document choices (D21), on the drawn passport page too. Synthetic, no accuracy claim.
ALL = ["AADHAAR", "PAN", "PASSPORT"]
ELSEWHERE = {"AADHAAR": (390, 170, 221, 265), "PAN": (390, 210, 221, 265), "PASSPORT": (700, 170, 221, 265)}
SECOND = {"AADHAAR": (700, 170, 221, 265), "PAN": (60, 210, 221, 265), "PASSPORT": (300, 170, 221, 265)}


@pytest.mark.parametrize("kind", ALL)
def test_every_choice_finds_its_photograph_missing_and_ambiguous_outcomes(kind):
    found = locate_portrait(card_jpeg(kind), kind)
    assert found.portrait_found and found.issues == [] and found.profile == kind
    none = locate_portrait(card_jpeg(kind, []), kind)
    assert not none.portrait_found and "PORTRAIT_NOT_FOUND" in none.issues and none.crop_bgr is None
    two = locate_portrait(card_jpeg(kind, [PHOTO[kind], SECOND[kind]]), kind)
    assert not two.portrait_found and "MULTIPLE_FACES" in two.issues and two.crop_bgr is None


@pytest.mark.parametrize("kind", ALL)
def test_every_choice_refuses_a_face_where_it_does_not_belong(kind):
    o = locate_portrait(card_jpeg(kind, [ELSEWHERE[kind]]), kind)
    assert not o.portrait_found and "PORTRAIT_OUTSIDE_EXPECTED_REGION" in o.issues
    assert o.crop_bgr is None and o.region is None


@pytest.mark.parametrize("kind", ALL)
def test_every_choice_reports_a_blurred_photograph_as_unclean(kind):
    buf = io.BytesIO()
    card_with_portraits(kind).filter(ImageFilter.GaussianBlur(5)).save(buf, "JPEG", quality=92)
    o = locate_portrait(buf.getvalue(), kind)
    assert not (o.portrait_found and o.issues == [])

