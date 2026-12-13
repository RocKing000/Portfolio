"""Presentation-attack detection (PAD) interface.

No PAD model ships with this repository. A face detector, a quality metric or a challenge is NOT PAD, so when no verified
model is installed ``get_pad()`` reports ``available = False`` and the backend can never confirm liveness
(it returns INCONCLUSIVE / PAD_UNAVAILABLE). Heuristics must not be registered here as if they were AI-based PAD.

To add a model: record its source, licence, weights/training-data terms and SHA-256 in docs/biometrics, implement
``PadModel`` for its exact preprocessing, evaluate it on consented data, then pin the hash below.

Two entry points share the hash allow-list and are otherwise separate:
* ``get_pad()`` / ``PadModel``: per-frame scores for the liveness measurement route.
* ``assess_pad()`` / ``PadProvider``: the provider boundary. It returns a ``PadAssessment`` on its own, without any liveness
  challenge or result. With no approved provider the answer is UNAVAILABLE; under EKYC_SYNTHETIC_TEST_MODE=true it is SIMULATED.
"""
from __future__ import annotations

import hashlib
import math
import os
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

import numpy as np

from app.core.config import settings
from app.schemas.programme_contracts import SYNTHETIC_TEST_MODE_ENVIRONMENT, CheckOutcome, PadAssessment, ProviderRef


@dataclass(frozen=True)
class PadStatus:
    available: bool
    reason: str | None  # why unavailable
    model_id: str | None = None
    model_version: str | None = None


class PadModel(Protocol):
    model_id: str
    model_version: str

    def bona_fide_score(self, face_bgr: np.ndarray) -> float:
        """Probability-like score in [0, 1] that the crop shows a live (bona fide) presentation."""
        ...


# SHA-256 values of PAD files that have been reviewed and approved. Empty on purpose: nothing is approved yet.
APPROVED_PAD_SHA256: frozenset[str] = frozenset()

_override: PadModel | None = None


def set_pad_for_tests(model: PadModel | None) -> None:
    """Test hook only (never called by the service)."""
    global _override
    _override = model


def get_pad() -> tuple[PadModel | None, PadStatus]:
    if _override is not None:
        return _override, PadStatus(True, None, _override.model_id, _override.model_version)
    path = settings.liveness_pad_model
    if not path:
        return None, PadStatus(False, "PAD_MODEL_NOT_INSTALLED")
    p = Path(path)
    if not p.is_file():
        return None, PadStatus(False, "PAD_MODEL_MISSING")
    digest = hashlib.sha256(p.read_bytes()).hexdigest()
    if digest not in APPROVED_PAD_SHA256 or digest != settings.liveness_pad_sha256.lower():
        return None, PadStatus(False, "PAD_MODEL_UNVERIFIED")
    return None, PadStatus(False, "PAD_RUNTIME_NOT_IMPLEMENTED")  # a verified file still needs a reviewed runtime adapter


@dataclass(frozen=True)
class PadProviderSpec:
    """What an approval covers. Any change to one of these values needs a new approval."""
    provider: str
    model: str
    version: str
    licence: str
    model_sha256: str
    threshold: float  # bona fide score at or above this passes


class PadProvider(Protocol):
    spec: PadProviderSpec
    model_path: Path  # local file; the service never downloads one

    def bona_fide_score(self, face_bgr: np.ndarray) -> float:
        """Score in [0, 1] that the crop shows a bona fide presentation."""
        ...


# Reviewed provider releases, including their thresholds. Empty on purpose: no provider, model or threshold is approved.
# A provider is used only when its spec is listed here AND its hash is in APPROVED_PAD_SHA256 AND the file matches.
APPROVED_PAD_PROVIDERS: frozenset[PadProviderSpec] = frozenset()


def synthetic_test_mode() -> bool:
    return os.environ.get(SYNTHETIC_TEST_MODE_ENVIRONMENT, "").strip().lower() == "true"


class SimulatedPadAdapter:
    """Stands in for a provider in synthetic test environments only. It looks at nothing and produces no score."""

    def __init__(self) -> None:
        if not synthetic_test_mode():
            raise RuntimeError(f"The simulated PAD adapter requires {SYNTHETIC_TEST_MODE_ENVIRONMENT}=true")


def pad_provider_problem(provider: PadProvider) -> str | None:
    """Reason code why this provider may not be used, or None when it may."""
    spec = provider.spec
    if spec not in APPROVED_PAD_PROVIDERS or spec.model_sha256 not in APPROVED_PAD_SHA256:
        return "PAD_PROVIDER_NOT_APPROVED"
    if not all(v.strip() for v in (spec.provider, spec.model, spec.version, spec.licence)):
        return "PAD_PROVIDER_METADATA_INCOMPLETE"
    if not (math.isfinite(spec.threshold) and 0.0 <= spec.threshold <= 1.0):
        return "PAD_THRESHOLD_INVALID"
    path = Path(provider.model_path)
    if not path.is_file():
        return "PAD_MODEL_MISSING"
    if hashlib.sha256(path.read_bytes()).hexdigest() != spec.model_sha256:
        return "PAD_MODEL_HASH_MISMATCH"
    return None


def _unavailable(reason: str) -> PadAssessment:
    return PadAssessment(outcome=CheckOutcome.UNAVAILABLE, explanation=f"{reason}: presentation attack detection was not performed.",
                         provider_ref=ProviderRef(provider="none", simulated=False))


def assess_pad(face_bgr: np.ndarray | None, provider: PadProvider | SimulatedPadAdapter | None = None) -> PadAssessment:
    """One PAD answer for one face crop. The crop stays in memory; nothing is logged or stored."""
    if provider is None and synthetic_test_mode():
        provider = SimulatedPadAdapter()
    if provider is None:
        return _unavailable("NO_APPROVED_PAD_PROVIDER")
    if isinstance(provider, SimulatedPadAdapter):
        if not synthetic_test_mode():
            return _unavailable("NO_APPROVED_PAD_PROVIDER")
        return PadAssessment(outcome=CheckOutcome.SIMULATED,
                             explanation="SIMULATED: synthetic test mode; no presentation attack detection was performed.",
                             provider_ref=ProviderRef(provider="simulated-pad", simulated=True))
    problem = pad_provider_problem(provider)
    if problem:
        return _unavailable(problem)

    spec = provider.spec
    ref = ProviderRef(provider=spec.provider, model=spec.model, version=spec.version, threshold=spec.threshold, simulated=False)

    def inconclusive(explanation: str) -> PadAssessment:
        return PadAssessment(outcome=CheckOutcome.INCONCLUSIVE, explanation=explanation, provider_ref=ref)

    if face_bgr is None or face_bgr.size == 0:
        return inconclusive("PAD_NO_FACE_CROP: there was no usable face to examine.")
    try:
        score = float(provider.bona_fide_score(face_bgr))
    except Exception:  # noqa: BLE001 - a provider failure is never a pass; its message is not repeated
        return inconclusive("PAD_PROVIDER_ERROR: the provider did not return a result.")
    if not (math.isfinite(score) and 0.0 <= score <= 1.0):
        return inconclusive("PAD_SCORE_INVALID: the provider returned a value outside 0 to 1.")
    passed = score >= spec.threshold
    return PadAssessment(outcome=CheckOutcome.PASSED if passed else CheckOutcome.FAILED, score=score,
                         explanation="PAD_BONA_FIDE" if passed else "PAD_ATTACK_SUSPECTED", provider_ref=ref)
