"""Face matching (document portrait vs selfie).

Interface: ``FaceMatchingProvider``. The mock derives a deterministic similarity
from the two image hashes; it performs no biometric comparison whatsoever.
"""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import FaceMatchRequest, FaceMatchResponse, MockScenario
from modules._shared import resolve_outcome, status_for

REFERENCE_THRESHOLD = 0.80


class FaceMatchingProvider(Protocol):
    name: str

    def match(self, request: FaceMatchRequest) -> FaceMatchResponse: ...


class MockFaceMatchingProvider:
    name = "mock"

    def match(self, request: FaceMatchRequest) -> FaceMatchResponse:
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
