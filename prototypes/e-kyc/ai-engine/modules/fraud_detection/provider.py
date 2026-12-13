"""Document fraud detection. Interface: ``FraudDetectionProvider``.

No fraud detection exists. The mock emits synthetic signals and runs only under EKYC_SYNTHETIC_TEST_MODE=true (its answer is
then SIMULATED, never a pass); otherwise it answers UNAVAILABLE with risk UNKNOWN, never LOW.
"""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import (DocumentImageRequest, FraudDetectionResponse, FraudSignal, MockScenario,
                                   ProcessingStatus)
from modules._shared import resolve_outcome, status_for
from modules.liveness.pad import synthetic_test_mode


class FraudDetectionProvider(Protocol):
    name: str

    def analyse(self, request: DocumentImageRequest) -> FraudDetectionResponse: ...


class MockFraudDetectionProvider:
    name = "mock"

    def analyse(self, request: DocumentImageRequest) -> FraudDetectionResponse:
        img = decode_image(request.image)
        if not synthetic_test_mode():
            return FraudDetectionResponse(status=ProcessingStatus.UNAVAILABLE, is_mock=False, provider="none",
                                          risk_score=0.0, risk_level="UNKNOWN")
        outcome = resolve_outcome(request.scenario, assess_quality(img))
        rng = img.rng("fraud")
        signals: list[FraudSignal] = []
        if outcome == MockScenario.SPOOF:
            score = round(rng.uniform(0.70, 0.95), 3)
            signals.append(FraudSignal(code="SCREEN_REPLAY_SUSPECTED", severity="HIGH",
                                       description="Simulated signal: document may be displayed on a screen"))
        elif outcome == MockScenario.LOW_CONFIDENCE:
            score = round(rng.uniform(0.30, 0.50), 3)
            signals.append(FraudSignal(code="GLARE_OBSCURES_FIELDS", severity="MEDIUM",
                                       description="Simulated signal: parts of the document are hard to inspect"))
        else:
            score = round(rng.uniform(0.02, 0.12), 3)
        level = "HIGH" if score >= 0.7 else "MEDIUM" if score >= 0.3 else "LOW"
        return FraudDetectionResponse(status=status_for(outcome), risk_score=score, risk_level=level, signals=signals)
