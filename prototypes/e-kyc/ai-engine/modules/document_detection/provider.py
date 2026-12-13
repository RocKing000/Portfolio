"""Document detection / image quality.

Interface: ``DocumentDetectionProvider``.

``OpenCvDocumentDetectionProvider`` (offline, no model files) measures whether a four-sided outline can be found and the
quality of what is inside it. ``documentDetected`` means only that: not that the outline is an identity document. The
thresholds are the preprocessing heuristics, not calibrated on real documents.

``MockDocumentDetectionProvider`` uses only brightness/contrast statistics and returns a synthetic quad (test mode only).
"""
from __future__ import annotations

import base64
from typing import Protocol

import cv2
import numpy as np

from app.common.imaging import assess_quality, decode_image
from app.core.config import settings
from app.schemas.contracts import (DocumentDetectionResponse, DocumentImageRequest, ImageQuality, MockScenario,
                                   ProcessingStatus)
from modules._shared import resolve_outcome, status_for
from modules.image_preprocessing.preprocess import (MIN_SIDE, ImageRejected, PreprocessOptions, assess, decode, find_document_quad,
                                                    glare_fraction, warp)

EDGE = 0.01            # an outline corner closer to the frame edge than this means the document may be cut off
NOTHING_EDGES = 0.001  # share of edge pixels below which the frame holds no visible detail at all


class DocumentDetectionProvider(Protocol):
    name: str

    def detect(self, request: DocumentImageRequest) -> DocumentDetectionResponse: ...


def base64_bytes(request: DocumentImageRequest) -> bytes:
    try:
        return base64.b64decode(request.image.content_base64, validate=True)
    except ValueError as exc:
        raise ImageRejected("INVALID_BASE64", "Image is not valid base64") from exc


def _edge_share(bgr: np.ndarray) -> float:
    scale = min(1.0, 800 / max(bgr.shape[:2]))
    small = cv2.resize(bgr, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
    gray = cv2.GaussianBlur(cv2.cvtColor(small, cv2.COLOR_BGR2GRAY), (5, 5), 0)
    return float((cv2.Canny(gray, 50, 150) > 0).mean())


class OpenCvDocumentDetectionProvider:
    """Answers:

    * outline found, no issue          SUCCESS
    * outline found, with issue codes  LOW_CONFIDENCE
    * no visible detail at all         LOW_CONFIDENCE, not detected (a retake is justified)
    * detail but no outline            FAILED, not detected: a full-frame scan or a cut-off card looks like this, so it is
                                       "could not tell", never "there is no document" (the backend asks a person)
    """

    name = "opencv"

    def detect(self, request: DocumentImageRequest) -> DocumentDetectionResponse:
        opts = PreprocessOptions(max_bytes=settings.max_image_bytes)
        frame = decode(base64_bytes(request), opts)  # magic bytes, size and pixel limits are checked before decoding
        height, width = frame.shape[:2]
        card, quad = frame, find_document_quad(frame)
        if quad is not None:
            warped = warp(frame, quad)
            if min(warped.shape[:2]) >= MIN_SIDE:
                card = warped
            else:
                quad = None
        measured = assess(card, opts)
        issues = list(measured.issues)
        if glare_fraction(card) > opts.max_glare_fraction:
            issues.append("GLARE")
        if quad is not None:
            if any(x <= width * EDGE or x >= width * (1 - EDGE) or y <= height * EDGE or y >= height * (1 - EDGE)
                   for x, y in quad):
                issues.append("CUT_OFF")
            status = ProcessingStatus.LOW_CONFIDENCE if issues else ProcessingStatus.SUCCESS
        elif _edge_share(frame) < NOTHING_EDGES:
            issues.append("NOTHING_VISIBLE")
            status = ProcessingStatus.LOW_CONFIDENCE
        else:
            issues.append("BOUNDARY_NOT_FOUND")
            status = ProcessingStatus.FAILED
        return DocumentDetectionResponse(
            status=status, is_mock=False, provider=self.name,
            document_detected=quad is not None,
            corners=[] if quad is None else [[int(round(float(x))), int(round(float(y)))] for x, y in quad],
            quality=ImageQuality(width=width, height=height, brightness=measured.brightness, contrast=measured.contrast,
                                 is_acceptable=not issues, issues=issues),
            warnings=[f"QUALITY_{i}" for i in issues],
        )


class MockDocumentDetectionProvider:
    name = "mock"

    def detect(self, request: DocumentImageRequest) -> DocumentDetectionResponse:
        img = decode_image(request.image)
        quality = assess_quality(img)
        outcome = resolve_outcome(request.scenario, quality)
        w, h = img.image.width, img.image.height
        detected = outcome != MockScenario.FAILURE
        mx, my = int(w * 0.08), int(h * 0.12)
        corners = [[mx, my], [w - mx, my], [w - mx, h - my], [mx, h - my]] if detected else []
        return DocumentDetectionResponse(
            status=status_for(outcome),
            document_detected=detected,
            corners=corners,
            quality=quality,
            warnings=[f"QUALITY_{i}" for i in quality.issues],
        )
