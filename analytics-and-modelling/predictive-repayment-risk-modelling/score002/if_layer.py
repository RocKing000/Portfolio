"""IsolationForestLayer (Layer 4A)"""

from __future__ import annotations

from pathlib import Path
from typing import Optional

import joblib
import numpy as np
import pandas as pd

from score002.pipeline import LayerBase

_IF_REGISTRY = Path(__file__).parent / "model_registry" / "if_v0.17.0"
_OUTLIER_PCT  = 0.08


def _load_if_model() -> tuple:
    """Load IF model and feature list. Returns (iso, features) or (None, None)."""
    iso_path  = _IF_REGISTRY / "isolation_forest.joblib"
    feat_path = _IF_REGISTRY / "features.joblib"
    if not iso_path.exists() or not feat_path.exists():
        return None, None
    iso      = joblib.load(iso_path)
    features = joblib.load(feat_path)
    return iso, features


def _prep_X(df: pd.DataFrame, features: list) -> np.ndarray:
    """Align features, fill NaN, return float matrix."""
    avail = [f for f in features if f in df.columns]
    X = df[avail].copy()
    for col in X.columns:
        if not pd.api.types.is_numeric_dtype(X[col]):
            X[col] = pd.factorize(X[col].fillna("__missing__"))[0].astype(float)
        else:
            med = X[col].median()
            X[col] = X[col].fillna(med if pd.notna(med) else 0.0)
    missing = [f for f in features if f not in df.columns]
    if missing:
        for col in missing:
            X[col] = 0.0
        X = X[features]
    return X.values.astype(float)


class IsolationForestLayer(LayerBase):
    """Layer 4A: Isolation Forest - Structural Cliff detector."""

    name = "Structural Cliff (Layer 4A)"

    def __init__(self, outlier_pct: float = _OUTLIER_PCT):
        self.outlier_pct = outlier_pct
        self._iso, self._features = _load_if_model()
        self._threshold: Optional[float] = None
        self._score_min: Optional[float] = None
        self._score_max: Optional[float] = None

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        """Compute the IF score threshold from the training set."""
        if self._iso is None:
            return
        non_def = train_df[train_df[label_col] == 0]
        if len(non_def) == 0:
            return
        X = _prep_X(non_def, self._features)
        raw = self._iso.decision_function(X)
        raw_scores = -raw
        self._score_min = float(raw_scores.min())
        self._score_max = float(raw_scores.max())
        scores = (raw_scores - self._score_min) / (self._score_max - self._score_min + 1e-9)
        self._threshold = float(np.percentile(scores, (1 - self.outlier_pct) * 100))

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        n = len(df)
        if self._iso is None:
            return pd.DataFrame({
                "if_anomaly_score": np.zeros(n),
                "if_outlier_flag":  np.full(n, -1, dtype=int),
            }, index=df.index)

        X = _prep_X(df, self._features)
        raw        = self._iso.decision_function(X)
        raw_scores = -raw
        if self._score_min is not None and self._score_max is not None:
            s_min, s_max = self._score_min, self._score_max
        else:
            s_min, s_max = raw_scores.min(), raw_scores.max()
        scores = (raw_scores - s_min) / (s_max - s_min + 1e-9)

        if self._threshold is not None:
            thresh = self._threshold
        else:
            thresh = float(np.percentile(scores, (1 - self.outlier_pct) * 100))

        flags = (scores >= thresh).astype(int)

        return pd.DataFrame({
            "if_anomaly_score": scores,
            "if_outlier_flag":  flags,
        }, index=df.index)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        if "if_outlier_flag" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")
        if "pipeline_band" in score_df.columns:
            band = score_df["pipeline_band"].copy()
        elif "ew_band" in score_df.columns:
            band = score_df["ew_band"].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)
        band[score_df["if_outlier_flag"] == 1] = "High Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "if_outlier_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["if_outlier_flag"] == 1
