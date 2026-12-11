"""Is this camera frame good enough to capture automatically?

A check only: nothing is stored, no text or value leaves this module, and it never verifies a document. The uploaded image
is assessed again by the normal verification, which remains the only authority on what the document is.

Answers are issue codes. ``ready`` is true only when there are none.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from typing import Optional

import numpy as np

from modules.field_extraction.classify import classify
from modules.image_preprocessing.preprocess import PreprocessOptions, decode, find_document_quad, preprocess

# Heuristics for synthetic and bench use; not calibrated on real documents.
EDGE = 0.01              # a detected corner or line closer to the frame edge than this means the document is cut off
MIN_TEXT_WIDTH = 0.30    # without a detected card outline, the text must span at least this share of the frame
DARK_BELOW, BRIGHT_ABOVE = 40, 230   # whole-picture mean grey level, used only when there is no face to measure
_ADDRESS = re.compile(r"ADDRESS|FATHER|SPOUSE|LEGAL GUARDIAN|FILE NO")
# Printed on the front of the two-sided documents. A "back" showing one of these and no address is the front again.
_FRONT_ONLY = re.compile(r"DATE OF BIRTH|\bDOB\b|PHOTO IDENTITY CARD")


@dataclass
class CaptureCheck:
    ready: bool
    issues: list[str] = field(default_factory=list)
    detected_type: Optional[str] = None


def _result(issues: list[str], detected: Optional[str] = None) -> CaptureCheck:
    return CaptureCheck(not issues, issues, detected)


def check_document(raw: bytes, engine, catalogue, *, expected_type: Optional[str], primary_side: bool,
                   opts: PreprocessOptions = PreprocessOptions()) -> CaptureCheck:
    pre = preprocess(raw, opts)
    if pre.quality.issues:                      # do not spend an OCR pass on a frame that would be refused anyway
        return _result(list(pre.quality.issues))

    original = decode(raw, opts)
    height, width = original.shape[:2]
    quad = find_document_quad(original)
    if quad is not None and any(x <= width * EDGE or x >= width * (1 - EDGE) or y <= height * EDGE or y >= height * (1 - EDGE)
                                for x, y in quad):
        return _result(["CUT_OFF"])

    lines = engine.recognise(pre.image, hint=expected_type, side="FRONT" if primary_side else "BACK").lines
    if len(lines) < 2:
        return _result(["NO_DOCUMENT_TEXT"])
    if quad is None:
        h, w = pre.image.shape[:2]
        left, right = min(l.x0 for l in lines), max(l.x1 for l in lines)
        top, bottom = min(l.y0 for l in lines), max(l.y1 for l in lines)
        if left <= w * EDGE or right >= w * (1 - EDGE) or top <= h * EDGE or bottom >= h * (1 - EDGE):
            return _result(["CUT_OFF"])
        if right - left < w * MIN_TEXT_WIDTH:
            return _result(["TOO_FAR"])

    texts = [l.text for l in lines]
    found = classify(texts, catalogue, expected_type)
    detected = found.document_type
    joined = " ".join(texts).upper()
    has_mrz = "P<" in joined.replace(" ", "")

    if primary_side:
        if detected is None:
            return _result(["DOCUMENT_NOT_RECOGNISED"])
        if expected_type and detected != expected_type:
            return _result(["WRONG_DOCUMENT"], detected)
        # The address page of a passport can look like a passport to the classifier; the photo page has its own marks.
        if expected_type == "PASSPORT" and not has_mrz and "DATE OF BIRTH" not in joined:
            return _result(["WRONG_PAGE"], detected)
        return _result([], detected)

    if expected_type == "PASSPORT":
        if has_mrz:
            return _result(["SAME_PAGE_AS_BEFORE"], detected)
        if not _ADDRESS.search(joined):
            return _result(["WRONG_PAGE"], detected)
    elif expected_type and detected and detected != expected_type and found.confidence >= catalogue.high:
        return _result(["WRONG_DOCUMENT"], detected)
    elif _FRONT_ONLY.search(joined) and "ADDRESS" not in joined:
        return _result(["SAME_PAGE_AS_BEFORE"], detected)
    return _result([], detected)


def _brightness_issues(image) -> list[str]:
    mean = float(np.asarray(image.convert("L")).mean())
    return ["TOO_DARK"] if mean < DARK_BELOW else ["OVEREXPOSED"] if mean > BRIGHT_ABOVE else []


def check_selfie(image, face_engine) -> CaptureCheck:
    """Exactly one face, usable framing and quality. This is not liveness and says nothing about who the face belongs to."""
    issues = list(face_engine.analyse(image).issues)
    # With no face there is nothing to measure on the face, but a dark or washed-out picture can still be named.
    if "NO_FACE" in issues:
        issues += [i for i in _brightness_issues(image) if i not in issues]
    return _result(issues)
