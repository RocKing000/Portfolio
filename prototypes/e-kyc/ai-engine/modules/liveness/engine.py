"""Real face analysis for Phase 3 liveness (YuNet detector, OpenCV only) plus challenge observation.

What this module is, and is not:
* It MEASURES: face count, framing, size, pose estimate from 5 landmarks, light, glare, sharpness.
* It does NOT decide liveness, approve anyone or change any session. The .NET backend owns every decision.
* A detected face, acceptable quality or an observed head turn is NOT presentation-attack detection (see pad.py).
* Landmarks, crops and embeddings never leave this module: only derived numbers are returned, nothing is logged or stored.
"""
from __future__ import annotations

import hashlib
import io
import threading
from dataclasses import dataclass, field
from pathlib import Path

import cv2
import numpy as np
from PIL import Image

from app.common.imaging import MAX_PIXELS, InvalidImageError
from app.core.config import settings

DETECTOR_ID = "yunet"
SCHEMA = "liveness-observation/1.0"
MAX_DETECT_SIDE = 640  # frames are downscaled for detection only: bounds CPU per frame

# Untuned defaults chosen from geometry, NOT from an evaluation on real faces (see docs/biometrics).
FACE_MIN_AREA_RATIO = 0.06
FACE_MAX_AREA_RATIO = 0.60
MAX_CENTRE_OFFSET = 0.25
MIN_BRIGHTNESS, MAX_BRIGHTNESS = 50.0, 215.0
MAX_GLARE_RATIO = 0.08
MIN_SHARPNESS = 12.0
MAX_ABS_ROLL_DEG = 25.0
TURN_THRESHOLD = 0.22     # |yaw index| at or above this counts as a turn
CENTRE_THRESHOLD = 0.12   # |yaw index| at or below this counts as centred
MIN_FRAMES_PER_STEP = 2   # a step must be held for this many consecutive usable frames
MIN_INTER_EYE_PX = 40.0   # below this (in the downscaled frame) the eyes are too small to measure
MIN_EYE_CONTRAST = 35.0

STEPS = ("TURN_LEFT", "TURN_RIGHT", "CENTRE")


class DetectorUnavailable(RuntimeError):
    def __init__(self, code: str):
        super().__init__(code)
        self.code = code


@dataclass
class FrameObservation:
    face_count: int
    detector_score: float | None = None
    face_area_ratio: float | None = None
    centre_offset_x: float | None = None
    centre_offset_y: float | None = None
    # Positive = nose toward the image's right = subject turned toward THEIR left. Frames must be unmirrored.
    yaw_index: float | None = None
    roll_deg: float | None = None
    brightness: float | None = None
    glare_ratio: float | None = None
    sharpness: float | None = None
    # Heuristic vertical extent of the dark eye region relative to the eye distance; None = cannot tell. See eye_openness().
    eye_openness: float | None = None
    issues: list[str] = field(default_factory=list)
    crop_bgr: "np.ndarray | None" = field(default=None, repr=False)  # in-memory only, for PAD; never serialised

    @property
    def usable(self) -> bool:
        return self.face_count == 1 and not self.issues


class FaceEngine:
    """Lazy, thread-safe wrapper around cv2.FaceDetectorYN. The model file must already be on disk: nothing is downloaded."""

    def __init__(self, model_path: str | Path | None = None):
        self._path = Path(model_path or settings.liveness_detector_model)
        self._lock = threading.Lock()
        self._detector: cv2.FaceDetectorYN | None = None
        self._error: str | None = None
        self.model_sha256: str | None = None

    def _load(self) -> cv2.FaceDetectorYN:
        if self._detector is not None:
            return self._detector
        if self._error:
            raise DetectorUnavailable(self._error)
        if not self._path.is_file():
            self._error = "DETECTOR_MODEL_MISSING"
            raise DetectorUnavailable(self._error)
        try:
            self.model_sha256 = hashlib.sha256(self._path.read_bytes()).hexdigest()
            self._detector = cv2.FaceDetectorYN.create(str(self._path), "", (320, 320), 0.6, 0.3, 50)
        except Exception as exc:  # noqa: BLE001 - any loader failure means "unavailable", never a crash
            self._error = "DETECTOR_MODEL_INVALID"
            raise DetectorUnavailable(self._error) from exc
        return self._detector

    def readiness(self) -> dict:
        try:
            self._load()
            return {"detector": DETECTOR_ID, "ready": True, "modelSha256": self.model_sha256, "error": None}
        except DetectorUnavailable as exc:
            return {"detector": DETECTOR_ID, "ready": False, "modelSha256": None, "error": exc.code}

    def detect_faces(self, bgr: np.ndarray) -> list[tuple[float, float, float, float, float, np.ndarray]]:
        """All faces as (x, y, w, h, score, landmarks[5x2]) in the coordinates of ``bgr``. Measurement only; in memory only."""
        det = self._load()
        h0, w0 = bgr.shape[:2]
        scale = min(1.0, MAX_DETECT_SIDE / max(h0, w0))
        small = cv2.resize(bgr, (int(w0 * scale), int(h0 * scale))) if scale < 1.0 else bgr
        h, w = small.shape[:2]
        with self._lock:
            det.setInputSize((w, h))
            _, faces = det.detect(small)
        if faces is None:
            return []
        out = []
        for f in faces:
            lm = np.asarray(f[4:14], dtype=np.float32).reshape(5, 2) / scale
            out.append((float(f[0]) / scale, float(f[1]) / scale, float(f[2]) / scale, float(f[3]) / scale, float(f[14]), lm))
        return sorted(out, key=lambda t: t[2] * t[3], reverse=True)

    def analyse(self, image: Image.Image, with_crop: bool = False) -> FrameObservation:
        det = self._load()
        rgb = np.asarray(image.convert("RGB"))
        bgr = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)
        h0, w0 = bgr.shape[:2]
        scale = min(1.0, MAX_DETECT_SIDE / max(h0, w0))
        small = cv2.resize(bgr, (int(w0 * scale), int(h0 * scale))) if scale < 1.0 else bgr
        h, w = small.shape[:2]
        with self._lock:
            det.setInputSize((w, h))
            _, faces = det.detect(small)
        if faces is None or len(faces) == 0:
            return FrameObservation(face_count=0, issues=["NO_FACE"])
        faces = sorted(faces, key=lambda f: float(f[2] * f[3]), reverse=True)
        if len(faces) > 1:
            return FrameObservation(face_count=len(faces), issues=["MULTIPLE_FACES"])

        f = faces[0]
        x, y, bw, bh = (float(v) for v in f[:4])
        score = float(f[14])
        re, le, nose = f[4:6], f[6:8], f[8:10]  # subject's right eye (image left), left eye (image right), nose tip
        eye_mid_x = float((re[0] + le[0]) / 2)
        inter_eye = float(np.hypot(le[0] - re[0], le[1] - re[1])) or 1.0
        yaw_index = (float(nose[0]) - eye_mid_x) / inter_eye
        roll = float(np.degrees(np.arctan2(le[1] - re[1], le[0] - re[0])))

        x0, y0 = max(0, int(x)), max(0, int(y))
        x1, y1 = min(w, int(x + bw)), min(h, int(y + bh))
        crop = cv2.cvtColor(small[y0:y1, x0:x1], cv2.COLOR_BGR2GRAY) if x1 > x0 and y1 > y0 else None
        obs = FrameObservation(
            face_count=1, detector_score=round(score, 3),
            face_area_ratio=round(bw * bh / (w * h), 4),
            centre_offset_x=round((x + bw / 2) / w - 0.5, 3), centre_offset_y=round((y + bh / 2) / h - 0.5, 3),
            yaw_index=round(yaw_index, 3), roll_deg=round(roll, 1),
        )
        if crop is not None and crop.size:
            obs.brightness = round(float(crop.mean()), 1)
            obs.glare_ratio = round(float((crop >= 250).mean()), 4)
            norm = cv2.resize(crop, (128, max(8, int(128 * crop.shape[0] / crop.shape[1]))))
            obs.sharpness = round(float(cv2.Laplacian(norm, cv2.CV_64F).var()), 1)
        if with_crop and x1 > x0 and y1 > y0:
            obs.crop_bgr = small[y0:y1, x0:x1].copy()
        obs.issues = quality_issues(obs)
        if not obs.issues and abs(yaw_index) <= CENTRE_THRESHOLD:
            obs.eye_openness = eye_openness(cv2.cvtColor(small, cv2.COLOR_BGR2GRAY), re, le, inter_eye)
        return obs


def eye_openness(gray: np.ndarray, right_eye, left_eye, inter_eye: float) -> float | None:
    """EXPERIMENTAL image heuristic, not a trained eye-state model and not evaluated on real faces.

    YuNet gives one point per eye and no eyelid points, so this looks at a small box around each point and measures how tall
    the dark part (iris, lashes) is. An open eye is taller than a closed one. The number only means something compared with the
    same person's earlier frames; the backend does that comparison. Returns None whenever it cannot tell: eyes too small, box
    outside the picture, too little contrast (glare, occlusion) or the two eyes disagreeing.
    """
    if inter_eye < MIN_INTER_EYE_PX:
        return None
    values = []
    for point in (right_eye, left_eye):
        cx, cy = float(point[0]), float(point[1])
        # Wide enough to tolerate a displaced eye point, low enough to leave the eyebrow out.
        x0, x1 = int(cx - 0.32 * inter_eye), int(cx + 0.32 * inter_eye) + 1
        y0, y1 = int(cy - 0.21 * inter_eye), int(cy + 0.21 * inter_eye) + 1
        if x0 < 0 or y0 < 0 or x1 > gray.shape[1] or y1 > gray.shape[0]:
            return None
        box = gray[y0:y1, x0:x1].astype(np.float32)
        skin = float(np.percentile(box, 70))
        if skin - float(box.min()) < MIN_EYE_CONTRAST:
            return None
        count, labels, stats, centres = cv2.connectedComponentsWithStats((box < skin * 0.68).astype(np.uint8))
        # The eye is the largest dark patch reasonably close to the eye point.
        near = [i for i in range(1, count)
                if np.hypot(centres[i][0] - (cx - x0), centres[i][1] - (cy - y0)) <= 0.25 * inter_eye]
        if not near:
            return None
        eye = max(near, key=lambda i: stats[i, cv2.CC_STAT_AREA])
        per_column = (labels == eye).sum(axis=0)
        # Pixels per column (not the bounding box), so a curved lash line does not look tall.
        values.append(float(np.percentile(per_column[per_column > 0], 90)) / inter_eye)
    low, high = min(values), max(values)
    if low / high < 0.5:
        return None
    return round(sum(values) / 2, 3)


def quality_issues(o: FrameObservation) -> list[str]:
    """Capture-suitability codes. These describe the picture, not the person: they are never evidence of liveness."""
    issues: list[str] = []
    if o.face_area_ratio is not None:
        if o.face_area_ratio < FACE_MIN_AREA_RATIO:
            issues.append("FACE_TOO_SMALL")
        if o.face_area_ratio > FACE_MAX_AREA_RATIO:
            issues.append("FACE_TOO_LARGE")
    if o.centre_offset_x is not None and (abs(o.centre_offset_x) > MAX_CENTRE_OFFSET or abs(o.centre_offset_y or 0) > MAX_CENTRE_OFFSET):
        issues.append("OFF_CENTRE")
    if o.brightness is not None and not MIN_BRIGHTNESS <= o.brightness <= MAX_BRIGHTNESS:
        issues.append("POOR_LIGHT")
    if o.glare_ratio is not None and o.glare_ratio > MAX_GLARE_RATIO:
        issues.append("GLARE")
    if o.sharpness is not None and o.sharpness < MIN_SHARPNESS:
        issues.append("BLURRY")
    if o.roll_deg is not None and abs(o.roll_deg) > MAX_ABS_ROLL_DEG:
        issues.append("HEAD_TILTED")
    return issues


def pose_state(o: FrameObservation) -> str | None:
    """LEFT / RIGHT / CENTRE for a usable frame, None for anything in between or unusable."""
    if o.face_count != 1 or o.yaw_index is None or any(i in o.issues for i in ("NO_FACE", "MULTIPLE_FACES", "FACE_TOO_SMALL", "OFF_CENTRE")):
        return None
    if o.yaw_index >= TURN_THRESHOLD:
        return "TURN_LEFT"
    if o.yaw_index <= -TURN_THRESHOLD:
        return "TURN_RIGHT"
    if abs(o.yaw_index) <= CENTRE_THRESHOLD:
        return "CENTRE"
    return None


@dataclass
class StepObservation:
    step: str
    observed: bool
    frames_matched: int


def evaluate_challenge(observations: list[FrameObservation], expected: list[str]) -> list[StepObservation]:
    """Is each expected step seen, in order, for at least MIN_FRAMES_PER_STEP consecutive usable frames?

    This shows the head moved as instructed. It cannot tell a live person from a replayed or synthetic video that moves.
    """
    states = [pose_state(o) for o in observations]
    runs: list[tuple[str, int]] = []
    for s in states:
        if s is not None and runs and runs[-1][0] == s:
            runs[-1] = (s, runs[-1][1] + 1)
        elif s is not None:
            runs.append((s, 1))
        else:
            runs.append(("", 0))  # an unusable frame breaks a run
    result: list[StepObservation] = []
    cursor = 0
    for step in expected:
        found = False
        best = 0
        for i in range(cursor, len(runs)):
            name, n = runs[i]
            if name == step:
                best = max(best, n)
                if n >= MIN_FRAMES_PER_STEP:
                    found, cursor = True, i + 1
                    break
        result.append(StepObservation(step, found, best))
        if not found:
            # later steps cannot be satisfied out of order
            for later in expected[len(result):]:
                result.append(StepObservation(later, False, 0))
            break
    return result


_engine: FaceEngine | None = None


def get_engine() -> FaceEngine:
    global _engine
    if _engine is None:
        _engine = FaceEngine()
    return _engine


def decode_frame(raw: bytes) -> Image.Image:
    """JPEG or PNG only, with the pixel cap checked from the header before any pixel is decoded."""
    if not (raw[:3] == b"\xff\xd8\xff" or raw[:8] == b"\x89PNG\r\n\x1a\n"):
        raise InvalidImageError("Only JPEG and PNG images are accepted")
    img = Image.open(io.BytesIO(raw))
    if img.width * img.height > MAX_PIXELS:
        raise InvalidImageError("Image has too many pixels")
    img.load()
    return img
