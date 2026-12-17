"""Document portrait localisation on a photographed Aadhaar card, PAN card or passport data page (YuNet; OpenCV only).

What it does: rectifies the page, tries the four right-angle orientations, looks for exactly one face inside the region where
that document type carries its photograph (``portrait_profiles.json``), and measures that face.
What it does NOT do: read text, judge authenticity, or ever substitute another face or the whole page for a portrait. No face:
"portrait not found". A face only outside the expected region: an unsupported layout. Two comparable faces: ambiguous. There is
no fallback in any of these. Crops and landmarks stay inside this module. The values are untuned and unvalidated.
"""
from __future__ import annotations

import time
from dataclasses import dataclass, field

import cv2
import numpy as np

from modules.face_match.profiles import Profile, current
from modules.image_preprocessing.preprocess import (PreprocessOptions, decode, find_document_quad, rotate, warp)
from modules.liveness.engine import get_engine

SCHEMA = "face-match-observation/1.1"


@dataclass
class PortraitObservation:
    decoded: bool = True
    page_rectified: bool = False
    rotation_deg: int = 0
    page_width: int | None = None
    page_height: int | None = None
    faces_total: int = 0
    faces_in_photo_region: int = 0
    portrait_found: bool = False
    detector_score: float | None = None
    face_width_px: int | None = None
    face_height_ratio: float | None = None
    sharpness: float | None = None
    brightness: float | None = None
    glare_ratio: float | None = None
    roll_deg: float | None = None
    profile: str = "DEFAULT"
    profile_version: str = ""
    region: tuple[float, float, float, float] | None = None  # x, y, width, height as fractions of the rectified, upright page
    issues: list[str] = field(default_factory=list)  # capture/quality codes; never identity or authenticity claims
    crop_bgr: np.ndarray | None = None  # in memory only, for a server-side comparison; never returned, logged or stored


def _upright(box) -> bool:
    lm = box[5]
    return float((lm[0][1] + lm[1][1]) / 2) < float(lm[2][1]) < float((lm[3][1] + lm[4][1]) / 2)  # eyes, nose, mouth


# A much smaller second face (a printed "ghost" image) is ignored; a second face of comparable size is ambiguous.
CARD_MIN_FACE_H = 0.10
GHOST_AREA_RATIO = 0.5


def _comparable(faces: list) -> list:
    faces = sorted(faces, key=lambda b: b[2] * b[3], reverse=True)
    return [b for b in faces if b[2] * b[3] >= GHOST_AREA_RATIO * faces[0][2] * faces[0][3]] if faces else []


def _split(boxes: list, profile: Profile, w: int, h: int) -> tuple[list, list]:
    """(faces where this document type carries its photograph, upright faces that are somewhere else)."""
    inside, outside = [], []
    for b in boxes:
        x, y, bw, bh = b[:4]
        if not _upright(b) or bh / h < CARD_MIN_FACE_H:
            continue
        (inside if profile.contains((x + bw / 2) / w, (y + bh / 2) / h, bh / h) else outside).append(b)
    if inside and profile.any_rival_is_ambiguous:
        rivals = _comparable(inside + outside)
        if len(rivals) > 1:
            return rivals, outside  # which of them is the holder cannot be told: ambiguous, never a choice
    return _comparable(inside), outside


def _measure(page: np.ndarray, box) -> dict:
    x, y, bw, bh, score, lm = box
    H, W = page.shape[:2]
    fx0, fy0, fx1, fy1 = max(0, int(x)), max(0, int(y)), min(W, int(x + bw)), min(H, int(y + bh))
    face = cv2.cvtColor(page[fy0:fy1, fx0:fx1], cv2.COLOR_BGR2GRAY)
    norm = cv2.resize(face, (128, max(8, int(128 * face.shape[0] / max(1, face.shape[1])))))
    re, le = lm[0], lm[1]
    return {
        "score": round(score, 3), "width": int(bw), "ratio": round(bh / H, 3),
        "sharp": round(float(cv2.Laplacian(norm, cv2.CV_64F).var()), 1), "bright": round(float(face.mean()), 1),
        "glare": round(float((face >= 250).mean()), 4),
        "roll": round(float(np.degrees(np.arctan2(le[1] - re[1], le[0] - re[0]))), 1),
    }


def locate_portrait(raw: bytes, document_type: str = "PASSPORT") -> PortraitObservation:
    """Raises ImageRejected for undecodable input and DetectorUnavailable when the detector model is missing."""
    bgr = decode(raw, PreprocessOptions(max_bytes=8 * 1024 * 1024))
    profiles = current()
    profile, q = profiles.for_type(document_type), profiles.quality
    obs = PortraitObservation(profile=profile.name, profile_version=profiles.version)
    quad = find_document_quad(bgr)
    if quad is not None:
        warped = warp(bgr, quad)
        if min(warped.shape[:2]) >= 64:
            bgr, obs.page_rectified = warped, True
    engine = get_engine()
    best: tuple | None = None  # (rank, rotation, page, faces in region, faces elsewhere, all faces)
    for deg in (0, 90, 180, 270):
        page = rotate(bgr, deg)
        h, w = page.shape[:2]
        if w / h < profile.min_page_aspect:
            continue  # this document is landscape; this orientation cannot be it
        boxes = engine.detect_faces(page)
        region, elsewhere = _split(boxes, profile, w, h)
        rank = (len(region), len(elsewhere), len(boxes))
        if best is None or rank > best[0]:
            best = (rank, deg, page, region, elsewhere, boxes)
        if region:
            break
    if best is None:  # no orientation has the shape of this document
        obs.issues.append("PAGE_NOT_LANDSCAPE")
        obs.page_height, obs.page_width = bgr.shape[:2]
        return obs
    _, deg, page, region, elsewhere, boxes = best
    obs.rotation_deg = deg
    obs.page_height, obs.page_width = page.shape[:2]
    obs.faces_total, obs.faces_in_photo_region = len(boxes), len(region)
    if not region:
        obs.issues.append("PORTRAIT_NOT_FOUND")
        if elsewhere:
            obs.issues.append("PORTRAIT_OUTSIDE_EXPECTED_REGION")
        return obs
    if len(region) > 1:
        obs.issues.append("MULTIPLE_FACES")
        return obs
    m = _measure(page, region[0])
    obs.portrait_found = True
    x, y, bw, bh = (int(v) for v in region[0][:4])
    H, W = page.shape[:2]
    x0, y0, x1, y1 = max(0, x), max(0, y), min(W, x + bw), min(H, y + bh)
    # Where on the rectified, upright page the photograph is. A location, not a measurement of the face.
    obs.region = (round(x0 / W, 4), round(y0 / H, 4), round((x1 - x0) / W, 4), round((y1 - y0) / H, 4))
    obs.crop_bgr = page[y0:y1, x0:x1].copy()
    obs.detector_score, obs.face_width_px, obs.face_height_ratio = m["score"], m["width"], m["ratio"]
    obs.sharpness, obs.brightness, obs.glare_ratio, obs.roll_deg = m["sharp"], m["bright"], m["glare"], m["roll"]
    if m["width"] < q.min_face_width_px:
        obs.issues.append("PORTRAIT_LOW_RESOLUTION")
    if m["sharp"] < q.min_sharpness:
        obs.issues.append("BLURRY")
    if not q.min_brightness <= m["bright"] <= q.max_brightness:
        obs.issues.append("POOR_LIGHT")
    if m["glare"] > q.max_glare_ratio:
        obs.issues.append("GLARE")
    if abs(m["roll"]) > q.max_roll_deg:
        obs.issues.append("HEAD_TILTED")
    return obs


def timed(raw: bytes) -> tuple[PortraitObservation, int]:
    t = time.perf_counter()
    o = locate_portrait(raw)
    return o, int((time.perf_counter() - t) * 1000)
