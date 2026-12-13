"""Face detection. Interface: ``FaceDetectionProvider``; the mock returns a centred synthetic box, in synthetic test mode only."""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import FaceBox, FaceDetectionResponse, MockScenario, SingleImageRequest
from modules._shared import confidence, resolve_outcome, status_for
from modules.face_matching.provider import require_synthetic_test_mode


class FaceDetectionProvider(Protocol):
    name: str

    def detect(self, request: SingleImageRequest) -> FaceDetectionResponse: ...


class MockFaceDetectionProvider:
    name = "mock"

    def detect(self, request: SingleImageRequest) -> FaceDetectionResponse:
        img = decode_image(request.image)
        require_synthetic_test_mode("FACE_DETECTION_UNAVAILABLE")
        quality = assess_quality(img)
        outcome = resolve_outcome(request.scenario, quality)
        w, h = img.image.width, img.image.height
        faces = [] if outcome == MockScenario.FAILURE else [
            FaceBox(x=int(w * 0.32), y=int(h * 0.18), width=int(w * 0.36), height=int(h * 0.52))
        ]
        return FaceDetectionResponse(
            status=status_for(outcome),
            face_count=len(faces),
            faces=faces,
            confidence=confidence(img.rng("face"), outcome),
            quality=quality,
            warnings=[] if faces else ["NO_FACE_DETECTED"],
        )
