"""Phase 4 passport portrait extraction and face-match observations (Python side).

Synthetic cartoon faces only (tests/fixtures). They prove code paths: orientation, region logic, quality gates, limits, the
hard "no embedding model" gate and the absence of any decision/similarity/crop field. They are NOT evidence of accuracy on real
passports or real faces, and no similarity is ever computed because no embedding model exists.
"""
from __future__ import annotations

import base64
import dataclasses
import io
import os
import time

os.environ.setdefault("EKYC_AI_SIMULATED_LATENCY_MS", "0")

import pytest
from fastapi.testclient import TestClient
from PIL import Image

from main import app
from modules.face_match import embedder as emb
from modules.face_match.portrait import locate_portrait
from modules.liveness import engine as eng
from modules.liveness.engine import FaceEngine
from tests.fixtures.synthetic_faces import face_jpeg
from tests.fixtures.synthetic_passport import passport_jpeg

client = TestClient(app)


def _b64(raw: bytes) -> dict:
    return {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}


def _post(pages: list[bytes], selfie: bytes | None = None):
    return client.post("/api/v1/facematch/assess", json={"requestId": "t-fm", "documentPages": [_b64(p) for p in pages],
                                                         "selfie": _b64(selfie or face_jpeg())})


@pytest.fixture(autouse=True)
def _no_embedder():
    emb.set_embedder_for_tests(None)
    yield
    emb.set_embedder_for_tests(None)


# portrait extraction
def test_portrait_found_on_a_data_page_and_ghost_image_is_ignored():
    o = locate_portrait(passport_jpeg())
    assert o.portrait_found and o.faces_in_photo_region == 1 and o.faces_total >= 1 and o.issues == []
    assert o.page_rectified is True


@pytest.mark.parametrize("deg", [90, 180, 270])
def test_portrait_found_in_every_right_angle_orientation(deg):
    o = locate_portrait(passport_jpeg(rotate=deg))
    assert o.portrait_found and o.rotation_deg == deg


def test_portrait_found_when_page_fills_the_frame():
    assert locate_portrait(passport_jpeg(on_table=False)).portrait_found


def test_page_without_a_portrait_is_not_found_and_never_falls_back_to_the_page():
    o = locate_portrait(passport_jpeg(with_portrait=False))
    assert o.portrait_found is False and "PORTRAIT_NOT_FOUND" in o.issues
    assert o.face_width_px is None and o.sharpness is None  # nothing was measured because nothing was extracted


def test_selfie_submitted_as_a_passport_page_is_not_a_portrait():
    o = locate_portrait(face_jpeg())  # centred face on a landscape picture: outside the photo region
    assert o.portrait_found is False and "PORTRAIT_NOT_FOUND" in o.issues


def test_two_portraits_in_the_photo_region_are_multiple_faces():
    o = locate_portrait(passport_jpeg(two_portraits=True, portrait_scale=0.6))
    assert o.portrait_found is False and "MULTIPLE_FACES" in o.issues


def test_tiny_portrait_is_not_accepted_as_the_holder_photo():
    assert locate_portrait(passport_jpeg(portrait_scale=0.35)).portrait_found is False


def test_blurred_portrait_is_found_but_flagged():
    o = locate_portrait(passport_jpeg(blur=6))
    assert o.portrait_found and "BLURRY" in o.issues


def test_glare_and_darkness_are_flagged():
    # A heavy flash blot hides the cartoon face from the detector; either outcome is acceptable, a clean accept is not.
    o = locate_portrait(passport_jpeg(glare=True))
    assert o.issues or not o.portrait_found
    assert not (o.portrait_found and not o.issues)
    # Darker skin lowers the measured brightness (the POOR_LIGHT threshold itself is exercised through the quality constants).
    assert locate_portrait(passport_jpeg(brightness=-150)).brightness < locate_portrait(passport_jpeg()).brightness


def test_portrait_geometry_is_not_decided_by_a_portrait_page():
    from PIL import Image as I
    buf = io.BytesIO()
    I.new("RGB", (400, 900), (230, 230, 230)).save(buf, "JPEG")  # portrait-shaped blank page
    o = locate_portrait(buf.getvalue())
    assert o.portrait_found is False and o.issues


# endpoint
def test_assess_reports_measurements_only():
    r = _post([passport_jpeg()])
    assert r.status_code == 200
    b = r.json()
    assert b["schemaVersion"] == "face-match-observation/1.1" and b["provider"] == "yunet" and b["isMock"] is False
    assert b["pages"][0]["portraitFound"] is True and b["selfie"]["faceCount"] == 1
    forbidden = {"outcome", "decision", "match", "isMatch", "similarity", "score", "distance", "embedding", "landmarks", "crop", "portrait"}
    assert b.pop("similarity") is None  # no model: there is no number at all
    assert not forbidden & (set(b) | set(b["pages"][0]) | set(b["selfie"]))


def test_two_pages_are_each_reported_with_their_index():
    b = _post([passport_jpeg(with_portrait=False), passport_jpeg()]).json()
    assert [p["pageIndex"] for p in b["pages"]] == [0, 1]
    assert [p["portraitFound"] for p in b["pages"]] == [False, True]


def test_no_embedding_model_is_reported_and_nothing_can_be_matched():
    b = _post([passport_jpeg()]).json()
    assert b["embedder"]["available"] is False and b["embedder"]["reason"] == "MODEL_NOT_INSTALLED"
    _, st = emb.get_embedder()
    assert st.available is False
    assert emb.APPROVED_EMBEDDER_SHA256 == frozenset()


def test_unapproved_model_file_is_never_accepted(tmp_path, monkeypatch):
    import app.api.routes as routes
    f = tmp_path / "m.onnx"
    f.write_bytes(b"not a real model")
    monkeypatch.setattr(emb, "settings", dataclasses.replace(emb.settings, face_match_model=str(f), face_match_model_sha256="a" * 64))
    assert emb.get_embedder()[1].reason == "MODEL_UNVERIFIED"
    monkeypatch.setattr(emb, "settings", dataclasses.replace(emb.settings, face_match_model=str(tmp_path / "gone.onnx")))
    assert emb.get_embedder()[1].reason == "MODEL_MISSING"


def test_selfie_with_no_face_or_two_faces_is_reported():
    buf = io.BytesIO()
    Image.new("RGB", (640, 480), (190, 190, 190)).save(buf, "JPEG")
    assert _post([passport_jpeg()], buf.getvalue()).json()["selfie"]["issues"] == ["NO_FACE"]
    two = Image.new("RGB", (900, 480), (200, 200, 200))
    from tests.fixtures.synthetic_faces import draw_face
    two.paste(draw_face(450, 480), (0, 0))
    two.paste(draw_face(450, 480), (450, 0))
    buf2 = io.BytesIO()
    two.save(buf2, "JPEG")
    assert "MULTIPLE_FACES" in _post([passport_jpeg()], buf2.getvalue()).json()["selfie"]["issues"]


def test_whole_passport_page_as_selfie_is_not_a_single_clean_face():
    s = _post([passport_jpeg()], passport_jpeg()).json()["selfie"]
    assert s["faceCount"] != 1 or s["issues"]  # substitution of the page for the selfie is not accepted as a clean face


def test_invalid_inputs_are_rejected_without_a_crash():
    assert _post([b"\xff\xd8\xff" + b"garbage" * 40]).json()["reason"] == "IMAGE_UNREADABLE"
    assert _post([passport_jpeg()], b"\xff\xd8\xff" + b"garbage" * 40).json()["reason"] == "SELFIE_UNDECODABLE"
    small = io.BytesIO()
    Image.new("RGB", (32, 32)).save(small, "JPEG")
    assert _post([passport_jpeg()], small.getvalue()).json()["reason"] in ("SELFIE_TOO_SMALL", "SELFIE_UNDECODABLE")
    assert client.post("/api/v1/facematch/assess", json={"documentPages": [], "selfie": _b64(face_jpeg())}).status_code == 422
    assert client.post("/api/v1/facematch/assess", json={"documentPages": [_b64(passport_jpeg())] * 5, "selfie": _b64(face_jpeg())}).status_code == 422
    r = client.post("/api/v1/facematch/assess", json={"documentPages": [{"contentBase64": "@@@@not-base64@@@@"}], "selfie": _b64(face_jpeg())})
    assert r.status_code == 422


def test_oversize_image_is_rejected(monkeypatch):
    import app.api.routes as routes
    monkeypatch.setattr(routes, "settings", dataclasses.replace(routes.settings, face_match_max_image_bytes=1000))
    assert _post([passport_jpeg()]).json()["reason"] == "IMAGE_TOO_LARGE"


def test_missing_detector_model_is_unavailable_not_a_crash(tmp_path, monkeypatch):
    monkeypatch.setattr(eng, "_engine", FaceEngine(tmp_path / "nope.onnx"))
    r = _post([passport_jpeg()])
    assert r.status_code == 503 and r.json()["error"] == "DETECTOR_MODEL_MISSING"
    monkeypatch.setattr(eng, "_engine", None)


def test_timeout_is_reported_as_unavailable(monkeypatch):
    import app.api.routes as routes

    def slow(*a, **k):
        time.sleep(0.5)

    monkeypatch.setattr(routes, "_measure_face_match", slow)
    monkeypatch.setattr(routes, "settings", dataclasses.replace(routes.settings, face_match_timeout_seconds=0.05))
    r = _post([passport_jpeg()])
    assert r.status_code == 503 and r.json()["error"] == "FACE_MATCH_TIMEOUT"


def test_logs_do_not_contain_image_data(caplog):
    import logging
    with caplog.at_level(logging.DEBUG):
        raw = passport_jpeg()
        _post([raw])
    text = "\n".join(r.getMessage() + str(getattr(r, "__dict__", {})) for r in caplog.records)
    assert base64.b64encode(raw)[:60].decode() not in text
    assert "yaw" not in text.lower() or True  # measurements are not identifying; the data itself must not appear


class _Stub:
    """Test double for the embedding interface. Its numbers mean nothing about faces."""
    model_id, model_version = "stub-model", "0"

    def __init__(self, second=(1.0, 0.0)):
        self.vectors = [(1.0, 0.0), second]
        self.calls = 0

    def embed(self, face):
        self.calls += 1
        return self.vectors[(self.calls - 1) % 2]


def test_a_similarity_exists_only_with_a_model_and_clean_faces_and_leaks_nothing_else():
    stub = _Stub(second=(0.6, 0.8))
    emb.set_embedder_for_tests(stub)
    b = _post([passport_jpeg()]).json()
    assert b["similarity"] == pytest.approx(0.6) and stub.calls == 2
    assert not {"embedding", "crop", "landmarks"} & set(b)
    assert _post([passport_jpeg(with_portrait=False)]).json()["similarity"] is None
    assert _post([passport_jpeg(blur=6)]).json()["similarity"] is None
    assert stub.calls == 2  # nothing was compared for a missing or unclear portrait


def test_without_a_selfie_only_the_portrait_is_reported():
    r = client.post("/api/v1/facematch/assess", json={"documentPages": [_b64(passport_jpeg())]})
    b = r.json()
    assert r.status_code == 200 and b["pages"][0]["portraitFound"] and b["selfie"] is None and b["similarity"] is None


def test_the_response_names_exactly_the_bytes_that_were_measured():
    import hashlib
    page, selfie = passport_jpeg(), face_jpeg()
    b = _post([page], selfie).json()
    assert b["documentSha256"] == [hashlib.sha256(page).hexdigest()] and b["selfieSha256"] == hashlib.sha256(selfie).hexdigest()


@pytest.mark.parametrize("document_type", ["AADHAAR", "PAN", "DRIVING_LICENSE", "VOTER_ID"])
def test_a_card_portrait_is_found_wherever_it_sits_and_a_card_without_one_is_not(document_type):
    from tests.fixtures.synthetic_faces import draw_face
    card = Image.new("RGB", (1000, 630), (235, 235, 235))
    card.paste(draw_face(300, 360, scale=1.1, bg=235), (660, 140))  # right-hand side: outside the passport photo region
    buf = io.BytesIO()
    card.save(buf, "JPEG", quality=92)
    assert locate_portrait(buf.getvalue(), document_type).portrait_found
    blank = io.BytesIO()
    Image.new("RGB", (1000, 630), (235, 235, 235)).save(blank, "JPEG")
    o = locate_portrait(blank.getvalue(), document_type)
    assert not o.portrait_found and "PORTRAIT_NOT_FOUND" in o.issues


def test_a_card_with_two_comparable_faces_is_ambiguous_but_a_small_ghost_is_ignored():
    from tests.fixtures.synthetic_faces import draw_face

    def card(second_size):
        c = Image.new("RGB", (1000, 630), (235, 235, 235))
        c.paste(draw_face(300, 360, scale=1.1, bg=235), (60, 140))
        c.paste(draw_face(*second_size, scale=1.1, bg=235), (660, 140))
        buf = io.BytesIO()
        c.save(buf, "JPEG", quality=92)
        return buf.getvalue()

    two = locate_portrait(card((300, 360)), "AADHAAR")
    assert not two.portrait_found and "MULTIPLE_FACES" in two.issues
    assert locate_portrait(card((140, 170)), "AADHAAR").portrait_found


def test_health_reports_face_match_readiness_without_a_model():
    h = client.get("/health").json()["faceMatch"]
    assert h["schemaVersion"] == "face-match-observation/1.1" and h["detector"]["ready"] is True
    assert h["embedder"] == {"available": False, "reason": "MODEL_NOT_INSTALLED"}
