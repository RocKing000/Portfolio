"""Presentation-attack detection (PAD) interface.

No PAD model ships with this repository. A face detector, a quality metric or a challenge is NOT PAD, so when no verified
model is installed ``get_pad()`` reports ``available = False`` and the backend can never confirm liveness
(it returns INCONCLUSIVE / PAD_UNAVAILABLE). Heuristics must not be registered here as if they were AI-based PAD.

To add a model: record its source, licence, weights/training-data terms and SHA-256 in docs/biometrics, implement
``PadModel`` for its exact preprocessing, evaluate it on consented data, then pin the hash below.
"""
from __future__ import annotations

import hashlib
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

import numpy as np

from app.core.config import settings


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
