"""Liveness detection. Interface: ``LivenessProvider``.

The mock is NOT a liveness check: it returns a deterministic synthetic score.
"""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import LivenessResponse, MockScenario, SingleImageRequest
from modules._shared import resolve_outcome, status_for


class LivenessProvider(Protocol):
    name: str

    def check(self, request: SingleImageRequest) -> LivenessResponse: ...


class MockLivenessProvider:
    name = "mock"

    def check(self, request: SingleImageRequest) -> LivenessResponse:
        img = decode_image(request.image)
        outcome = resolve_outcome(request.scenario, assess_quality(img))
        rng = img.rng("liveness")
        if outcome in (MockScenario.FAILURE, MockScenario.SPOOF):
            score = round(rng.uniform(0.05, 0.35), 3)
        elif outcome == MockScenario.LOW_CONFIDENCE:
            score = round(rng.uniform(0.55, 0.72), 3)
        else:
            score = round(rng.uniform(0.88, 0.99), 3)
        return LivenessResponse(
            status=status_for(outcome),
            liveness_score=score,
            is_live=score >= 0.75,
            method="PASSIVE_SINGLE_FRAME_MOCK",
            warnings=["SPOOF_ARTEFACTS_SIMULATED"] if outcome == MockScenario.SPOOF else [],
        )
