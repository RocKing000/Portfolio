"""Face matching (document portrait vs selfie).

Interface: ``FaceMatchingProvider``. The mock derives a deterministic similarity
from the two image hashes; it performs no biometric comparison whatsoever. It runs only under
EKYC_SYNTHETIC_TEST_MODE=true (its answer is then SIMULATED); otherwise face matching is unavailable.
"""
from __future__ import annotations

import os
from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import FaceMatchRequest, FaceMatchResponse, MockScenario
from app.schemas.programme_contracts import SYNTHETIC_TEST_MODE_ENVIRONMENT
from modules._shared import resolve_outcome, status_for
from modules.ocr.service import OcrUnavailable  # the service's "503, nothing was done" error (handled in main.py)

REFERENCE_THRESHOLD = 0.80


def require_synthetic_test_mode(code: str) -> None:
    """A mock face provider answers only in an isolated synthetic test environment."""
    if os.environ.get(SYNTHETIC_TEST_MODE_ENVIRONMENT, "").strip().lower() != "true":
        raise OcrUnavailable(code, "No approved provider is available", 503)


class FaceMatchingProvider(Protocol):
    name: str

    def match(self, request: FaceMatchRequest) -> FaceMatchResponse: ...


class MockFaceMatchingProvider:
    name = "mock"

    def match(self, request: FaceMatchRequest) -> FaceMatchResponse:
        require_synthetic_test_mode("FACE_MATCH_UNAVAILABLE")
        doc = decode_image(request.document_image)
        selfie = decode_image(request.selfie_image)
        outcome = resolve_outcome(request.scenario, assess_quality(selfie))
        rng = selfie.rng(doc.digest)
        if outcome == MockScenario.FAILURE:
            similarity = round(rng.uniform(0.15, 0.45), 3)
        elif outcome == MockScenario.LOW_CONFIDENCE:
            similarity = round(rng.uniform(0.62, 0.78), 3)
        else:
            similarity = round(rng.uniform(0.86, 0.97), 3)
        return FaceMatchResponse(
            status=status_for(outcome),
            similarity=similarity,
            is_match=similarity >= REFERENCE_THRESHOLD,
            reference_threshold=REFERENCE_THRESHOLD,
        )
