"""Passport portrait localisation on a photographed data page (YuNet from Phase 3; OpenCV only).

What it does: rectifies the page, tries the four right-angle orientations, looks for exactly one face inside the region where
a passport data page carries its photograph, and measures that face.
What it does NOT do: read text, judge authenticity, or ever substitute the whole page for a portrait. When no face is found in the
photo region the result is "portrait not found" - there is no fallback. Crops and landmarks stay inside this module.
"""
from __future__ import annotations

import time
from dataclasses import dataclass, field

import cv2
import numpy as np

from modules.image_preprocessing.preprocess import (PreprocessOptions, decode, find_document_quad, rotate, warp)
from modules.liveness.engine import get_engine

# Untuned geometry (see docs/biometrics/PASSPORT_PORTRAIT_EXTRACTION.md): the holder photograph sits in the left part of the
# landscape data page; the smaller "ghost" image and the machine-readable zone lie outside this region and are not counted.
MIN_PAGE_ASPECT = 1.25
REGION_X = (0.02, 0.46)        # face centre, fraction of page width
REGION_Y = (0.18, 0.88)        # face centre, fraction of page height
FACE_H_RATIO = (0.14, 0.65)    # face box height / page height
MIN_FACE_WIDTH_PX = 48
MIN_SHARPNESS, MIN_BRIGHTNESS, MAX_BRIGHTNESS, MAX_GLARE, MAX_ROLL = 12.0, 50.0, 215.0, 0.08, 25.0
SCHEMA = "face-match-observation/1.0"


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
    issues: list[str] = field(default_factory=list)  # capture/quality codes; never identity or authenticity claims
    crop_bgr: np.ndarray | None = None  # in memory only, for a server-side comparison; never returned, logged or stored


def _in_region(box, w: int, h: int) -> bool:
    x, y, bw, bh, _, lm = box
    cx, cy = (x + bw / 2) / w, (y + bh / 2) / h
    if not (REGION_X[0] <= cx <= REGION_X[1] and REGION_Y[0] <= cy <= REGION_Y[1]):
        return False
    if not FACE_H_RATIO[0] <= bh / h <= FACE_H_RATIO[1]:
        return False
    eyes_y = float((lm[0][1] + lm[1][1]) / 2)
    mouth_y = float((lm[3][1] + lm[4][1]) / 2)
    return eyes_y < float(lm[2][1]) < mouth_y  # upright: eyes above nose above mouth


# Cards other than the passport data page: the photograph can be on either side or half, so the whole card is searched.
# A much smaller second face (a printed "ghost" image) is ignored; a second face of comparable size is ambiguous.
CARD_MIN_FACE_H = 0.10
GHOST_AREA_RATIO = 0.5


def _upright(box) -> bool:
    lm = box[5]
    return float((lm[0][1] + lm[1][1]) / 2) < float(lm[2][1]) < float((lm[3][1] + lm[4][1]) / 2)


def _card_faces(boxes: list, h: int) -> list:
    faces = sorted((b for b in boxes if _upright(b) and b[3] / h >= CARD_MIN_FACE_H), key=lambda b: b[2] * b[3], reverse=True)
    return [b for b in faces if b[2] * b[3] >= GHOST_AREA_RATIO * faces[0][2] * faces[0][3]] if faces else []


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
    obs = PortraitObservation()
    quad = find_document_quad(bgr)
    if quad is not None:
        warped = warp(bgr, quad)
        if min(warped.shape[:2]) >= 64:
            bgr, obs.page_rectified = warped, True
    engine = get_engine()
    best: tuple | None = None  # (rotation, page, in-region boxes, all boxes)
    for deg in (0, 90, 180, 270):
        page = rotate(bgr, deg)
        h, w = page.shape[:2]
        data_page = document_type == "PASSPORT"
        if data_page and w / h < MIN_PAGE_ASPECT:
            continue  # a data page is landscape; this orientation cannot be it
        boxes = engine.detect_faces(page)
        region = [b for b in boxes if _in_region(b, w, h)] if data_page else _card_faces(boxes, h)
        if best is None or len(region) > len(best[2]) or (not best[2] and len(boxes) > len(best[3])):
            best = (deg, page, region, boxes)
        if region:
            break
    if best is None:  # no landscape orientation exists: not a data-page layout
        obs.issues.append("PAGE_NOT_LANDSCAPE")
        obs.page_height, obs.page_width = bgr.shape[:2]
        return obs
    deg, page, region, boxes = best
    obs.rotation_deg = deg
    obs.page_height, obs.page_width = page.shape[:2]
    obs.faces_total, obs.faces_in_photo_region = len(boxes), len(region)
    if not region:
        obs.issues.append("PORTRAIT_NOT_FOUND")
        return obs
    if len(region) > 1:
        obs.issues.append("MULTIPLE_FACES")
        return obs
    m = _measure(page, region[0])
    obs.portrait_found = True
    x, y, bw, bh = (int(v) for v in region[0][:4])
    obs.crop_bgr = page[max(0, y):y + bh, max(0, x):x + bw].copy()
    obs.detector_score, obs.face_width_px, obs.face_height_ratio = m["score"], m["width"], m["ratio"]
    obs.sharpness, obs.brightness, obs.glare_ratio, obs.roll_deg = m["sharp"], m["bright"], m["glare"], m["roll"]
    if m["width"] < MIN_FACE_WIDTH_PX:
        obs.issues.append("PORTRAIT_LOW_RESOLUTION")
    if m["sharp"] < MIN_SHARPNESS:
        obs.issues.append("BLURRY")
    if not MIN_BRIGHTNESS <= m["bright"] <= MAX_BRIGHTNESS:
        obs.issues.append("POOR_LIGHT")
    if m["glare"] > MAX_GLARE:
        obs.issues.append("GLARE")
    if abs(m["roll"]) > MAX_ROLL:
        obs.issues.append("HEAD_TILTED")
    return obs


def timed(raw: bytes) -> tuple[PortraitObservation, int]:
    t = time.perf_counter()
    o = locate_portrait(raw)
    return o, int((time.perf_counter() - t) * 1000)
