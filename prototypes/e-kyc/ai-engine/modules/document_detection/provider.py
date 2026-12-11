"""Document detection / image quality.

Interface: ``DocumentDetectionProvider``. Phase 1 ships ``MockDocumentDetectionProvider``
which uses only brightness/contrast statistics and returns a synthetic bounding quad.
"""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import DocumentDetectionResponse, DocumentImageRequest, MockScenario
from modules._shared import resolve_outcome, status_for


class DocumentDetectionProvider(Protocol):
    name: str

    def detect(self, request: DocumentImageRequest) -> DocumentDetectionResponse: ...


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
