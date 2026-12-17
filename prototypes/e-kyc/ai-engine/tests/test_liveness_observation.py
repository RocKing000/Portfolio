"""Phase 3 liveness observations (Python side).

All faces here are fictitious cartoon drawings (tests/fixtures/synthetic_faces.py). They prove the code paths
(detector, pose geometry, quality gates, challenge sequencing, limits, readiness, no-PAD behaviour). They are NOT
evidence of detection accuracy on real faces and NOT evidence of presentation-attack detection.
"""
from __future__ import annotations

import base64
import dataclasses
import io
import os

os.environ.setdefault("EKYC_AI_SIMULATED_LATENCY_MS", "0")

import pytest
from fastapi.testclient import TestClient
from PIL import Image

from main import app
from modules.liveness import engine as eng
from modules.liveness import pad as padmod
from modules.liveness.engine import FaceEngine, FrameObservation, evaluate_challenge, pose_state
from tests.fixtures.synthetic_faces import draw_face, face_jpeg

client = TestClient(app)


def _b64(raw: bytes) -> dict:
    return {"contentBase64": base64.b64encode(raw).decode(), "contentType": "image/jpeg"}


def _post(frames: list[bytes], expected=None):
    body = {"requestId": "t-live", "frames": [_b64(f) for f in frames]}
    if expected is not None:
        body["expectedChallenge"] = expected
    return client.post("/api/v1/liveness/assess", json=body)


@pytest.fixture(autouse=True)
def _no_pad():
    padmod.set_pad_for_tests(None)
    yield
    padmod.set_pad_for_tests(None)


def test_detects_one_face_and_reports_measurements_only():
    r = _post([face_jpeg()])
    assert r.status_code == 200
    body = r.json()
    f = body["frames"][0]
    assert body["schemaVersion"] == "liveness-observation/1.0" and body["isMock"] is False and body["provider"] == "yunet"
    assert f["faceCount"] == 1 and f["issues"] == []
    assert -0.12 <= f["yawIndex"] <= 0.12
    # no decision, no landmarks, no embedding of any kind in the response
    assert not {"outcome", "isLive", "approved", "landmarks", "embedding", "livenessScore"} & (set(body) | set(f))


def test_no_pad_model_is_reported_unavailable_and_scores_absent():
    body = _post([face_jpeg()]).json()
    assert body["pad"]["available"] is False and body["pad"]["reason"] == "PAD_MODEL_NOT_INSTALLED"
    assert body["frames"][0]["padScore"] is None


def test_pad_scores_are_only_present_when_a_pad_model_is_registered():
    class Fake:
        model_id, model_version = "fake-pad", "0"

        def bona_fide_score(self, crop):
            assert crop.ndim == 3  # a real crop reaches the model, in memory only
            return 0.9

    padmod.set_pad_for_tests(Fake())
    body = _post([face_jpeg(), face_jpeg(yaw=0.8)]).json()
    assert body["pad"] == {"available": True, "reason": None, "modelId": "fake-pad", "modelVersion": "0"}
    assert [f["padScore"] for f in body["frames"]] == [0.9, 0.9]


def test_a_configured_but_unapproved_pad_file_stays_unavailable(tmp_path, monkeypatch):
    f = tmp_path / "pad.onnx"
    f.write_bytes(b"not a real model")
    monkeypatch.setattr(padmod, "settings", dataclasses.replace(padmod.settings, liveness_pad_model=str(f)))
    assert padmod.get_pad()[1].reason == "PAD_MODEL_UNVERIFIED"
    monkeypatch.setattr(padmod, "settings", dataclasses.replace(padmod.settings, liveness_pad_model=str(tmp_path / "missing.onnx")))
    assert padmod.get_pad()[1].reason == "PAD_MODEL_MISSING"


def test_no_face_and_multiple_faces_are_reported():
    blank = Image.new("RGB", (640, 480), (190, 190, 190))
    buf = io.BytesIO()
    blank.save(buf, "JPEG")
    assert _post([buf.getvalue()]).json()["frames"][0]["issues"] == ["NO_FACE"]

    two = draw_face(cx=0.25, scale=0.8)
    second = draw_face(cx=0.75, scale=0.8)
    two.paste(second.crop((320, 0, 640, 480)), (320, 0))
    buf = io.BytesIO()
    two.save(buf, "JPEG")
    f = _post([buf.getvalue()]).json()["frames"][0]
    assert f["faceCount"] == 2 and f["issues"] == ["MULTIPLE_FACES"]


@pytest.mark.parametrize("kw,issue", [
    (dict(scale=0.25), "FACE_TOO_SMALL"),
    (dict(cx=0.92), "OFF_CENTRE"),
    (dict(brightness=-170), "POOR_LIGHT"),
    (dict(glare=True), "GLARE"),
])
def test_quality_issues_are_reported_as_codes(kw, issue):
    f = _post([face_jpeg(**kw)]).json()["frames"][0]
    # the cartoon may or may not be re-detected after the degradation; when it is, the matching code must be present
    if f["faceCount"] == 1:
        assert issue in f["issues"], f
    else:
        assert f["faceCount"] == 0 and f["issues"] == ["NO_FACE"]


def test_yaw_sign_follows_the_documented_convention():
    left = _post([face_jpeg(yaw=0.8)]).json()["frames"][0]["yawIndex"]     # nose toward image right = subject's left
    right = _post([face_jpeg(yaw=-0.8)]).json()["frames"][0]["yawIndex"]
    assert left > 0.22 and right < -0.10 and left - right > 0.5  # the cartoon is slightly asymmetric; the sign convention is what matters


def _o(yaw, *, issues=None, count=1):
    return FrameObservation(face_count=count, yaw_index=yaw, face_area_ratio=0.2, centre_offset_x=0, centre_offset_y=0, issues=issues or [])


def test_challenge_requires_order_and_hold():
    seq = [_o(0), _o(0.05), _o(0.4), _o(0.45), _o(-0.4), _o(-0.42), _o(0.0), _o(0.02)]
    steps = evaluate_challenge(seq, ["TURN_LEFT", "TURN_RIGHT", "CENTRE"])
    assert [s.observed for s in steps] == [True, True, True]
    # wrong order
    assert [s.observed for s in evaluate_challenge(seq, ["TURN_RIGHT", "TURN_LEFT"])] == [True, False]  # LEFT came before RIGHT, so it cannot follow it
    # a single-frame spike is not a held step
    assert [s.observed for s in evaluate_challenge([_o(0), _o(0.5), _o(0)], ["TURN_LEFT"])] == [False]
    # an unusable frame breaks the run
    assert [s.observed for s in evaluate_challenge([_o(0.5), _o(0.5, issues=["MULTIPLE_FACES"], count=2), _o(0.5)], ["TURN_LEFT"])] == [False]


def test_challenge_through_the_api_with_synthetic_turns():
    frames = [face_jpeg(), face_jpeg(), face_jpeg(yaw=0.8), face_jpeg(yaw=0.8), face_jpeg(), face_jpeg()]
    steps = _post(frames, ["TURN_LEFT", "CENTRE"]).json()["challengeSteps"]
    assert [s["observed"] for s in steps] == [True, True]
    # a challenge that was not performed is reported as not observed (and nothing here "fails" the applicant: .NET decides)
    steps = _post([face_jpeg()] * 4, ["TURN_LEFT"]).json()["challengeSteps"]
    assert steps == [{"step": "TURN_LEFT", "observed": False, "framesMatched": 0}]


def test_limits_and_invalid_input_are_rejected():
    assert _post([face_jpeg()] * 9).json()["reason"] == "TOO_MANY_FRAMES"
    assert _post([face_jpeg()], ["TURN_UP"]).json()["reason"] == "INVALID_CHALLENGE"
    assert _post([face_jpeg()], []).json()["reason"] == "INVALID_CHALLENGE"
    assert client.post("/api/v1/liveness/assess", json={"frames": []}).status_code == 422
    r = client.post("/api/v1/liveness/assess", json={"frames": [{"contentBase64": "@@@@not-base64@@@@"}]})
    assert r.status_code == 422
    small = io.BytesIO()
    Image.new("RGB", (32, 32)).save(small, "JPEG")
    assert _post([small.getvalue()]).json()["reason"] == "FRAME_TOO_SMALL"
    assert _post([b"\xff\xd8\xff" + b"garbage" * 20]).json()["reason"] == "FRAME_UNDECODABLE"


def test_oversize_frame_is_rejected(monkeypatch):
    import app.api.routes as routes
    monkeypatch.setattr(routes, "settings", dataclasses.replace(routes.settings, liveness_max_frame_bytes=1000))
    assert _post([face_jpeg()]).json()["reason"] == "FRAME_TOO_LARGE"


def test_missing_or_invalid_detector_model_is_unavailable_not_a_crash(tmp_path, monkeypatch):
    import app.api.routes as routes
    monkeypatch.setattr(eng, "_engine", FaceEngine(tmp_path / "nope.onnx"))
    r = _post([face_jpeg()])
    assert r.status_code == 503 and r.json()["error"] == "DETECTOR_MODEL_MISSING"
    bad = tmp_path / "bad.onnx"
    bad.write_bytes(b"garbage")
    monkeypatch.setattr(eng, "_engine", FaceEngine(bad))
    assert _post([face_jpeg()]).json()["error"] == "DETECTOR_MODEL_INVALID"
    assert client.get("/health").json()["liveness"]["detector"]["ready"] is False
    monkeypatch.setattr(eng, "_engine", None)


def test_timeout_is_reported_as_unavailable(monkeypatch):
    import app.api.routes as routes
    monkeypatch.setattr(routes, "settings", dataclasses.replace(routes.settings, liveness_timeout_seconds=0.0001))
    r = _post([face_jpeg()] * 3)
    assert r.status_code == 503 and r.json()["error"] == "LIVENESS_TIMEOUT"


def test_health_reports_liveness_readiness_and_detector_hash():
    body = client.get("/health").json()["liveness"]
    assert body["schemaVersion"] == "liveness-observation/1.0"
    assert body["detector"]["ready"] is True and len(body["detector"]["modelSha256"]) == 64
    assert body["pad"]["available"] is False
    assert body["maxFrames"] == 8


def test_yunet_face_detection_provider_is_a_real_detector_when_selected(monkeypatch):
    from app.schemas.contracts import ImagePayload, SingleImageRequest
    from modules.face_detection.yunet import YuNetFaceDetectionProvider
    p = YuNetFaceDetectionProvider()
    ok = p.detect(SingleImageRequest(image=ImagePayload(**_b64(face_jpeg()))))
    assert ok.is_mock is False and ok.face_count == 1
    buf = io.BytesIO()
    Image.new("RGB", (640, 480), (190, 190, 190)).save(buf, "JPEG")
    none = p.detect(SingleImageRequest(image=ImagePayload(**_b64(buf.getvalue()))))
    assert none.face_count == 0 and none.faces == []  # unlike the mock, an empty picture has no face


def test_logs_do_not_contain_image_data(caplog):
    import logging
    with caplog.at_level(logging.DEBUG):
        raw = face_jpeg()
        _post([raw])
    text = "\n".join(r.getMessage() + str(getattr(r, "__dict__", {})) for r in caplog.records)
    assert base64.b64encode(raw)[:60].decode() not in text


def test_pose_state_ignores_frames_with_quality_problems():
    assert pose_state(_o(0.5, issues=["FACE_TOO_SMALL"])) is None
    assert pose_state(_o(0.5)) == "TURN_LEFT" and pose_state(_o(-0.5)) == "TURN_RIGHT" and pose_state(_o(0.0)) == "CENTRE"
    assert pose_state(_o(0.17)) is None  # between thresholds: neither centred nor turned


def test_the_route_returns_every_measurement_the_engine_makes():
    # Regression: eye openness was measured but dropped from the response, so a blink could never be seen.
    opened, closed = (_post([face_jpeg(scale=0.85, eyes_closed=c)]).json()["frames"][0] for c in (False, True))
    assert closed["eyeOpenness"] < 0.55 * opened["eyeOpenness"]
    observed = {f.name for f in dataclasses.fields(FrameObservation)} - {"crop_bgr"}  # pixels never leave the service
    returned = {k.lower() for k in opened}
    assert not {n for n in observed if n.replace("_", "").lower() not in returned}


def test_a_single_frame_says_attack_detection_is_unavailable_and_claims_no_replay_check(monkeypatch):
    monkeypatch.setattr(padmod, "synthetic_test_mode", lambda: False)
    body = _post([face_jpeg()]).json()
    assert body["padAssessment"]["outcome"] == "UNAVAILABLE" and body["padAssessment"].get("score") is None
    assert body.get("injectionAssessment") is None


def test_a_sequence_is_examined_for_repeats_and_never_passes(monkeypatch):
    monkeypatch.setattr(padmod, "synthetic_test_mode", lambda: False)
    body = _post([face_jpeg(), face_jpeg()]).json()
    answer = body["injectionAssessment"]
    assert answer["outcome"] == "INCONCLUSIVE" and "DUPLICATE_FRAME" in answer["signals"]
    assert body["padAssessment"]["outcome"] == "UNAVAILABLE"


def test_synthetic_test_mode_marks_the_attack_answer_as_simulated(monkeypatch):
    monkeypatch.setattr(padmod, "synthetic_test_mode", lambda: True)
    answer = _post([face_jpeg()]).json()["padAssessment"]
    assert answer["outcome"] == "SIMULATED" and answer["providerRef"]["simulated"] is True
