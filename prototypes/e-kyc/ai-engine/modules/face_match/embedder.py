"""Face-embedding interface for 1:1 matching.

No embedding model ships with this repository and none has been approved (docs/biometrics/FACE_MATCH_MODEL_EVALUATION.md,
option C). ``get_embedder()`` therefore reports ``available = False`` and nothing in the service can produce a similarity.
Even a verified file would still need a reviewed runtime adapter (``RUNTIME_NOT_IMPLEMENTED``), and the .NET policy
additionally refuses to decide until a threshold has been calibrated on authorised data.

To add a model: record source, licence, weights and training-data terms and SHA-256 in docs/biometrics, implement
``Embedder`` for its exact preprocessing, calibrate a threshold, then pin the hash below and set the .NET policy.
"""
from __future__ import annotations

import hashlib
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

import numpy as np

from app.core.config import settings


@dataclass(frozen=True)
class EmbedderStatus:
    available: bool
    reason: str | None
    model_id: str | None = None
    model_version: str | None = None


class Embedder(Protocol):
    model_id: str
    model_version: str

    def embed(self, aligned_face_bgr: np.ndarray) -> np.ndarray:
        """Return an L2-normalised embedding for one aligned face crop. Never log, store or return it."""
        ...


# SHA-256 values of embedding files that have been reviewed and approved. Empty on purpose: nothing is approved.
APPROVED_EMBEDDER_SHA256: frozenset[str] = frozenset()

_override: Embedder | None = None


def set_embedder_for_tests(model: Embedder | None) -> None:
    """Test hook only (never called by the service)."""
    global _override
    _override = model


def cosine_similarity(model: Embedder, first_bgr: np.ndarray, second_bgr: np.ndarray) -> float | None:
    """Cosine of the two embeddings in [-1, 1]; None when it cannot be computed. A similarity, not a probability."""
    a, b = np.asarray(model.embed(first_bgr), dtype=float), np.asarray(model.embed(second_bgr), dtype=float)
    norm = float(np.linalg.norm(a) * np.linalg.norm(b))
    if a.shape != b.shape or not norm > 0:
        return None
    value = float(np.dot(a, b) / norm)
    return round(max(-1.0, min(1.0, value)), 6) if np.isfinite(value) else None


def get_embedder() -> tuple[Embedder | None, EmbedderStatus]:
    if _override is not None:
        return _override, EmbedderStatus(True, None, _override.model_id, _override.model_version)
    path = settings.face_match_model
    if not path:
        return None, EmbedderStatus(False, "MODEL_NOT_INSTALLED")
    p = Path(path)
    if not p.is_file():
        return None, EmbedderStatus(False, "MODEL_MISSING")
    digest = hashlib.sha256(p.read_bytes()).hexdigest()
    if digest not in APPROVED_EMBEDDER_SHA256 or digest != settings.face_match_model_sha256.lower():
        return None, EmbedderStatus(False, "MODEL_UNVERIFIED")
    return None, EmbedderStatus(False, "RUNTIME_NOT_IMPLEMENTED")
