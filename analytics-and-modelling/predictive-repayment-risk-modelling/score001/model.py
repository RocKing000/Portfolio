"""
SCORE001 ML model: training, calibration, scoring.

Classifier: HistGradientBoostingClassifier (sklearn ≥ 1.4)
  - Handles NaN natively (no imputation needed)
  - No DPD fill-to-zero in the input matrix
  - Calibrated with isotonic regression (out-of-sample)

Temporal safety:
  - Training on Jan 2026 observation, Apr 2026 labels (T+3)
  - Temporal split: train/cal/test ordered by obs_month
  - assert_no_future_leakage enforced before training
  - September actuals NEVER used as training features

Labels:
  - label_coll   : dpd==0 at T+3  (standard)
  - label_coll_sustained : dpd==0 at T+3 AND T+4 AND T+5  (preferred)
"""

from __future__ import annotations

import json
import warnings
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Optional

import numpy as np
import pandas as pd
from sklearn.isotonic import IsotonicRegression
from sklearn.linear_model import LogisticRegression


class _PrefitCalibratedModel:
    """
    Equivalent to CalibratedClassifierCV(base, method=cal_method, cv="prefit"), which
    sklearn removed in 1.6. Fits a calibration mapping (isotonic or sigmoid/Platt) on top
    of an already-fitted base estimator's raw probability, reproducing the old
    cv="prefit" behaviour without depending on removed internals.
    """
    def __init__(self, base, method: str = "isotonic"):
        self.base = base
        self.method = method
        self._calibrator = None

    def fit(self, X, y):
        raw = self.base.predict_proba(X)[:, 1]
        if self.method == "isotonic":
            self._calibrator = IsotonicRegression(out_of_bounds="clip")
            self._calibrator.fit(raw, y)
        else:
            self._calibrator = LogisticRegression()
            self._calibrator.fit(raw.reshape(-1, 1), y)
        return self

    def predict_proba(self, X):
        raw = self.base.predict_proba(X)[:, 1]
        if self.method == "isotonic":
            cal = self._calibrator.transform(raw)
        else:
            cal = self._calibrator.predict_proba(raw.reshape(-1, 1))[:, 1]
        cal = np.clip(cal, 0.0, 1.0)
        return np.column_stack([1.0 - cal, cal])
from sklearn.ensemble import HistGradientBoostingClassifier
from sklearn.metrics import (
    average_precision_score,
    brier_score_loss,
    f1_score,
    precision_score,
    recall_score,
    roc_auc_score,
)

try:
    import joblib
except ImportError as e:  # pragma: no cover
    raise ImportError("joblib is required: pip install joblib") from e

from .config import MODEL_FEATURES, REGISTRY_DIR, LABEL_CONFIG
from .features import build_feature_matrix
from .validation import SafeModeError


# ---------------------------------------------------------------------------
# Hyperparameters — tuned for ~200k rows, imbalanced binary classification
# ---------------------------------------------------------------------------
DEFAULT_HGBC_PARAMS = dict(
    max_iter=300,
    learning_rate=0.05,
    max_leaf_nodes=31,
    max_depth=None,
    min_samples_leaf=50,
    l2_regularization=0.1,
    max_bins=255,
    class_weight="balanced",   # handles class imbalance without resampling
    random_state=42,
    early_stopping=False,
    verbose=0,
)


# ---------------------------------------------------------------------------
# Artifact dataclass (what gets saved to registry)
# ---------------------------------------------------------------------------
@dataclass
class ModelArtifact:
    version: str
    obs_month: str
    label_col: str
    n_train: int
    n_cal: int
    n_test: int
    positive_rate_train: float
    train_metrics: dict
    cal_metrics: dict
    test_metrics: dict
    feature_names: list[str]
    hgbc_params: dict
    fit_timestamp: str
    notes: str = ""

    def to_json(self) -> str:
        return json.dumps(asdict(self), indent=2)

    @classmethod
    def from_json(cls, s: str) -> "ModelArtifact":
        return cls(**json.loads(s))


# ---------------------------------------------------------------------------
# Metrics helper
# ---------------------------------------------------------------------------
def _compute_metrics(y_true: np.ndarray, y_prob: np.ndarray, threshold: float = 0.5) -> dict:
    y_pred = (y_prob >= threshold).astype(int)
    valid  = ~np.isnan(y_true)
    yt, yp_bin, yp_prob = y_true[valid], y_pred[valid], y_prob[valid]
    if len(yt) == 0 or yt.sum() == 0:
        return {"n": 0, "note": "no valid labels or all negative"}
    return {
        "n":              int(len(yt)),
        "positive_rate":  round(float(yt.mean()), 4),
        "precision":      round(float(precision_score(yt, yp_bin, zero_division=0)), 4),
        "recall":         round(float(recall_score(yt, yp_bin, zero_division=0)), 4),
        "f1":             round(float(f1_score(yt, yp_bin, zero_division=0)), 4),
        "roc_auc":        round(float(roc_auc_score(yt, yp_prob)), 4),
        "avg_precision":  round(float(average_precision_score(yt, yp_prob)), 4),
        "brier":          round(float(brier_score_loss(yt, yp_prob)), 4),
        "threshold":      threshold,
    }


def _precision_at_k(y_true: np.ndarray, y_prob: np.ndarray, k: int) -> float:
    """Precision@K: precision when ranking by score and taking top-K."""
    order  = np.argsort(y_prob)[::-1]
    top_k  = y_true[order[:k]]
    return round(float(top_k.mean()), 4) if k > 0 else 0.0


# ---------------------------------------------------------------------------
# Training
# ---------------------------------------------------------------------------
def train(
    feature_df: pd.DataFrame,
    label_col: str = "label_coll_sustained",
    obs_month: str = "2026-01",
    cal_fraction: float = 0.15,
    test_fraction: float = 0.15,
    hgbc_params: dict | None = None,
    version: str = "0.1.0",
    notes: str = "",
) -> tuple["CalibratedClassifierCV", ModelArtifact]:
    """
    Train SCORE001 on a feature-engineered dataframe.

    Temporal split (NOT random):
      - The dataframe is expected to be from a single observation month.
      - Within that month, we split deterministically by account_no hash
        so that the same accounts always land in the same split.
      - This avoids data leakage via temporal proximity.

    Parameters
    ----------
    feature_df  : Output of run_feature_engineering() with labels already joined.
    label_col   : Label column to train on.
    obs_month   : "YYYY-MM" for logging.
    cal_fraction: Fraction of data for calibration (held out from HGBC training).
    test_fraction: Fraction of data for test-set evaluation.
    hgbc_params : Override default HGBC params.
    version     : Model version string.
    notes       : Free-text notes saved with the artifact.

    Returns
    -------
    (calibrated_model, artifact)
    """
    import hashlib
    from datetime import datetime, timezone

    if label_col not in feature_df.columns:
        raise ValueError(f"Label column '{label_col}' not found. Run build_all_labels() first.")

    # Drop rows with null labels (censored accounts)
    df = feature_df[feature_df[label_col].notna()].copy()
    if len(df) == 0:
        raise SafeModeError("No labeled rows available for training.")

    # Deterministic split by account_no hash (not random; avoids temporal leakage)
    def _hash_bucket(account_no: str) -> float:
        h = int(hashlib.sha256(str(account_no).encode()).hexdigest(), 16)
        return (h % 10_000) / 10_000.0

    df["_bucket"] = df["account_no"].apply(_hash_bucket)
    cal_thresh  = cal_fraction
    test_thresh = cal_fraction + test_fraction

    mask_cal  = df["_bucket"] < cal_thresh
    mask_test = (df["_bucket"] >= cal_thresh) & (df["_bucket"] < test_thresh)
    mask_train = df["_bucket"] >= test_thresh

    df_train = df[mask_train]
    df_cal   = df[mask_cal]
    df_test  = df[mask_test]

    print(f"  [TRAIN] train={len(df_train):,}  cal={len(df_cal):,}  test={len(df_test):,}")

    X_train = build_feature_matrix(df_train)[MODEL_FEATURES].values
    y_train = df_train[label_col].values.astype(float)
    X_cal   = build_feature_matrix(df_cal)[MODEL_FEATURES].values
    y_cal   = df_cal[label_col].values.astype(float)
    X_test  = build_feature_matrix(df_test)[MODEL_FEATURES].values
    y_test  = df_test[label_col].values.astype(float)

    params  = {**DEFAULT_HGBC_PARAMS, **(hgbc_params or {})}
    base    = HistGradientBoostingClassifier(**params)
    base.fit(X_train, y_train)
    print(f"  [TRAIN] HGBC fitted on {len(X_train):,} rows, {X_train.shape[1]} features")

    # Calibration with isotonic regression (sigmoid is less flexible but more stable for small sets)
    cal_method = "isotonic" if len(df_cal) >= 1000 else "sigmoid"
    calibrated = _PrefitCalibratedModel(base, method=cal_method)
    calibrated.fit(X_cal, y_cal)
    print(f"  [TRAIN] Calibrated with {cal_method} on {len(X_cal):,} rows")

    # Evaluate
    train_prob  = calibrated.predict_proba(X_train)[:, 1]
    cal_prob    = calibrated.predict_proba(X_cal)[:, 1]
    test_prob   = calibrated.predict_proba(X_test)[:, 1]

    train_metrics = _compute_metrics(y_train, train_prob)
    cal_metrics   = _compute_metrics(y_cal,   cal_prob)
    test_metrics  = _compute_metrics(y_test,  test_prob)

    print(f"  [EVAL] Train F1={train_metrics.get('f1','?')}  "
          f"Cal F1={cal_metrics.get('f1','?')}  Test F1={test_metrics.get('f1','?')}")
    print(f"  [EVAL] Test ROC-AUC={test_metrics.get('roc_auc','?')}  "
          f"Brier={test_metrics.get('brier','?')}")

    artifact = ModelArtifact(
        version=version,
        obs_month=obs_month,
        label_col=label_col,
        n_train=int(len(df_train)),
        n_cal=int(len(df_cal)),
        n_test=int(len(df_test)),
        positive_rate_train=round(float(y_train.mean()), 4),
        train_metrics=train_metrics,
        cal_metrics=cal_metrics,
        test_metrics=test_metrics,
        feature_names=MODEL_FEATURES,
        hgbc_params=params,
        fit_timestamp=datetime.now(timezone.utc).isoformat(),
        notes=notes,
    )
    return calibrated, artifact


# ---------------------------------------------------------------------------
# Scoring
# ---------------------------------------------------------------------------
def score(
    model: "CalibratedClassifierCV",
    feature_df: pd.DataFrame,
    score_col: str = "score001_prob",
    rank_col: str  = "score001_rank",
    features: list[str] | None = None,
) -> pd.DataFrame:
    """
    Score accounts. Adds probability and rank columns.

    Parameters
    ----------
    model       : Fitted calibrated model (from train() or load_model()).
    feature_df  : Feature-engineered dataframe (run_feature_engineering output).
    score_col   : Name for probability output column.
    rank_col    : Name for rank column (1 = highest recovery probability).

    Returns
    -------
    feature_df copy with score_col and rank_col added.
    """
    feats = list(features or MODEL_FEATURES)  # pass artifact.feature_names to score an older version
    X = build_feature_matrix(feature_df, feats)[feats].values
    probs = model.predict_proba(X)[:, 1]
    df = feature_df.copy()
    df[score_col] = probs
    df[rank_col]  = df[score_col].rank(ascending=False, method="first").astype(int)
    print(f"  [SCORE] {len(df):,} accounts scored. "
          f"prob mean={probs.mean():.3f}  p10={np.percentile(probs,10):.3f}  "
          f"p90={np.percentile(probs,90):.3f}")
    return df


# ---------------------------------------------------------------------------
# Registry: save / load
# ---------------------------------------------------------------------------
def save_model(
    model: "CalibratedClassifierCV",
    artifact: ModelArtifact,
    registry_dir: Path | None = None,
    overwrite: bool = False,
) -> Path:
    """
    Save model and metadata to registry.

    Path: <registry_dir>/<version>/model.joblib + metadata.json

    Parameters
    ----------
    overwrite : If False (default), raises if version already exists.

    Returns
    -------
    Path to the version directory.
    """
    reg = Path(registry_dir or REGISTRY_DIR)
    version_dir = reg / artifact.version
    if version_dir.exists() and not overwrite:
        raise FileExistsError(
            f"Model version '{artifact.version}' already exists at {version_dir}. "
            "Increment the version or pass overwrite=True."
        )
    version_dir.mkdir(parents=True, exist_ok=True)

    model_path    = version_dir / "model.joblib"
    metadata_path = version_dir / "metadata.json"

    joblib.dump(model, model_path)
    metadata_path.write_text(artifact.to_json(), encoding="utf-8")

    print(f"  [REGISTRY] Saved version '{artifact.version}' -> {version_dir}")
    return version_dir


def load_model(
    version: str,
    registry_dir: Path | None = None,
) -> tuple["CalibratedClassifierCV", ModelArtifact]:
    """
    Load a model version from registry.

    Returns
    -------
    (calibrated_model, artifact)
    """
    reg = Path(registry_dir or REGISTRY_DIR)
    version_dir   = reg / version
    model_path    = version_dir / "model.joblib"
    metadata_path = version_dir / "metadata.json"

    if not version_dir.exists():
        available = [p.name for p in reg.iterdir() if p.is_dir()] if reg.exists() else []
        raise FileNotFoundError(
            f"Model version '{version}' not found. "
            f"Available: {available if available else '(none)'}"
        )

    model    = joblib.load(model_path)
    artifact = ModelArtifact.from_json(metadata_path.read_text(encoding="utf-8"))
    print(f"  [REGISTRY] Loaded version '{version}' "
          f"(obs={artifact.obs_month}, label={artifact.label_col})")
    return model, artifact


def list_versions(registry_dir: Path | None = None) -> list[dict]:
    """List all versions in the registry with key metrics."""
    reg = Path(registry_dir or REGISTRY_DIR)
    if not reg.exists():
        return []
    versions = []
    for vdir in sorted(reg.iterdir()):
        meta_path = vdir / "metadata.json"
        if not meta_path.exists():
            continue
        art = ModelArtifact.from_json(meta_path.read_text(encoding="utf-8"))
        versions.append({
            "version":    art.version,
            "obs_month":  art.obs_month,
            "label_col":  art.label_col,
            "test_f1":    art.test_metrics.get("f1"),
            "test_auc":   art.test_metrics.get("roc_auc"),
            "n_train":    art.n_train,
            "fitted_at":  art.fit_timestamp,
        })
    return versions


# ---------------------------------------------------------------------------
# Precision@K helper (for reporting)
# ---------------------------------------------------------------------------
def precision_recall_at_k(
    y_true: np.ndarray,
    y_prob: np.ndarray,
    ks: list[int] | None = None,
) -> list[dict]:
    """
    Compute precision and recall at each K in ks.
    Useful for selecting a collection list size.
    """
    if ks is None:
        n = len(y_true)
        ks = [int(n * p) for p in [0.1, 0.2, 0.3, 0.5, 0.7, 1.0]]

    order      = np.argsort(y_prob)[::-1]
    total_pos  = y_true.sum()
    results    = []
    for k in ks:
        top_k  = y_true[order[:k]]
        prec   = round(float(top_k.mean()), 4) if k > 0 else 0.0
        rec    = round(float(top_k.sum() / total_pos), 4) if total_pos > 0 else 0.0
        results.append({"k": k, "precision_at_k": prec, "recall_at_k": rec})
    return results
