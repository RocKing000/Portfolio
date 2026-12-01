"""
SCORE002 — EWLayer
Wraps the trained Early Warning HGB model as a LayerBase.
Handles pre-screen gate, two-threshold band assignment, and cheap filters.
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Optional

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase
from score002.config import (
    EW_MODEL_FEATURES, EW_LABEL_COL, EW_REGISTRY_DIR,
)
from score002.filters import apply_filters, pre_screen_gate

_PHASE0_PATH = Path(__file__).parent / "outputs" / "phase0_audit" / "phase0_decisions.json"
_DEFAULT_HIGH_THRESH   = 0.600
_DEFAULT_MEDIUM_THRESH = 0.055


def _load_thresholds():
    if _PHASE0_PATH.exists():
        d = json.loads(_PHASE0_PATH.read_text())
        return d.get("high_threshold", _DEFAULT_HIGH_THRESH), \
               d.get("medium_threshold", _DEFAULT_MEDIUM_THRESH)
    return _DEFAULT_HIGH_THRESH, _DEFAULT_MEDIUM_THRESH


class EWLayer(LayerBase):
    """
    Layer 1: Early Warning model.
    Outputs: ew_score, ew_band (before cheap filters), pipeline_band (after filters).
    """

    name = "EW Model (Layer 1)"

    def __init__(self, version: str = "0.18.0"):
        self.version = version
        self.model = None
        self.high_thresh, self.medium_thresh = _load_thresholds()
        self._features = EW_MODEL_FEATURES

    def _load_model(self):
        import joblib
        registry_path = EW_REGISTRY_DIR / self.version
        # Try joblib first (new format), then pkl (legacy)
        candidates = list(registry_path.glob("*.joblib")) + list(registry_path.glob("ew_model_*.pkl"))
        if not candidates:
            raise FileNotFoundError(f"No model file found in {registry_path}")
        model_path = sorted(candidates)[-1]
        self.model = joblib.load(model_path)
        # Use the feature list stored with the model (config may be newer than the registry model)
        meta = registry_path / "metadata.json"
        if meta.exists():
            import json
            feats = json.loads(meta.read_text()).get("features")
            if feats:
                self._features = list(feats)

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        # EWLayer uses a pre-trained model; fit() is a no-op here.
        # Training is done via run_training.py.
        if self.model is None:
            self._load_model()

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        if self.model is None:
            self._load_model()
        avail = [f for f in self._features if f in df.columns]
        scores = self.model.predict_proba(df[avail])[:, 1]
        result = pd.DataFrame({"ew_score": scores}, index=df.index)

        # Raw band (before cheap filters)
        bands = pd.Series("Low Risk", index=df.index)
        bands[scores >= self.high_thresh]   = "High Risk"
        bands[(scores >= self.medium_thresh) & (scores < self.high_thresh)] = "Medium Risk"
        result["ew_band"] = bands

        return result

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        # Apply cheap filters on top of raw EW band
        if "ew_band" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")
        updated_band, _ = apply_filters(score_df, band_col="ew_band")
        return updated_band

    def pre_screen(self, df: pd.DataFrame) -> pd.Series:
        """Returns True = safe (skip all layers), False = must score."""
        return pre_screen_gate(df)
