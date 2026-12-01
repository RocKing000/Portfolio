"""
SCORE002 model training, scoring, and registry.

Uses the same HistGradientBoosting + isotonic calibration approach as SCORE001.
Score direction: ew_risk_score = P(goes delinquent next month).
High score = high risk = needs early intervention.
"""

from __future__ import annotations

import hashlib
import json
from dataclasses import dataclass, asdict
from pathlib import Path
from typing import Optional

import numpy as np
import pandas as pd
from sklearn.compose import ColumnTransformer
from sklearn.ensemble import HistGradientBoostingClassifier
from sklearn.isotonic import IsotonicRegression
from sklearn.metrics import roc_auc_score, average_precision_score
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import OrdinalEncoder
import joblib

from score002.config import EW_MODEL_FEATURES, EW_LABEL_COL, EW_REGISTRY_DIR  # noqa: E501


class IsotonicCalibratedPipeline:
    """
    Drop-in replacement for CalibratedClassifierCV(base, method='isotonic', cv='prefit').
    cv='prefit' was removed in sklearn 1.6; this wrapper is equivalent and version-stable.
    """
    def __init__(self, base_pipeline: Pipeline, isotonic: IsotonicRegression):
        self.base_pipeline = base_pipeline
        self.isotonic      = isotonic

    def predict_proba(self, X) -> np.ndarray:
        raw = self.base_pipeline.predict_proba(X)[:, 1]
        cal = self.isotonic.transform(raw)
        cal = np.clip(cal, 0.0, 1.0)
        return np.column_stack([1.0 - cal, cal])

    @property
    def calibrated_classifiers_(self):
        """Compatibility shim for code that navigates into the pipeline (e.g. SHAP)."""
        class _Compat:
            def __init__(self, pipeline):
                self.estimator = pipeline
        return [_Compat(self.base_pipeline)]


class RawScorePipeline:
    """
    Uncalibrated score (v0.20.0, R1 recipe): predict_proba returns the HGBC output as is.
    Same public surface as IsotonicCalibratedPipeline (base_pipeline, calibrated_classifiers_) so code that
    navigates into the pipeline keeps working. Scores rank accounts but are not calibrated probabilities.
    """
    def __init__(self, base_pipeline: Pipeline):
        self.base_pipeline = base_pipeline

    def predict_proba(self, X) -> np.ndarray:
        return self.base_pipeline.predict_proba(X)

    @property
    def calibrated_classifiers_(self):
        class _Compat:
            def __init__(self, pipeline):
                self.estimator = pipeline
        return [_Compat(self.base_pipeline)]


def threshold_tiers(calibrated_p, high: float = 0.80, medium: float | None = 0.50) -> np.ndarray:
    """
    Threshold-based tiers on a CALIBRATED probability (not the raw score): High = p >= high, Medium = medium <= p < high
    (or, if medium is None, Medium = everything below high -- used for a population with no honest Low segment), Low = p < medium.
    List size is whatever crosses the threshold each run, not a fixed count.
    """
    p = np.asarray(calibrated_p, dtype=float)
    tiers = np.full(len(p), "Low Risk", dtype=object)
    if medium is None:
        tiers[p < high] = "Medium Risk"
    else:
        tiers[(p >= medium) & (p < high)] = "Medium Risk"
    tiers[p >= high] = "High Risk"
    return tiers


def rank_tiers(scores, high: int, medium: int) -> np.ndarray:
    """
    Rank-based tiers for raw scores: top `high` accounts = 'High Risk', the next `medium` = 'Medium Risk', rest 'Low Risk'.
    Ties are broken by input order (stable), so a given score vector always yields the same tiers.
    """
    s = np.asarray(scores, dtype=float)
    order = np.argsort(-s, kind="stable")
    tiers = np.full(len(s), "Low Risk", dtype=object)
    tiers[order[:high]] = "High Risk"
    tiers[order[high:high + medium]] = "Medium Risk"
    return tiers


DEFAULT_HGBC_PARAMS = dict(
    max_iter=500,           # more trees with lower lr
    learning_rate=0.03,     # lower lr → better generalisation
    max_leaf_nodes=63,      # deeper trees capture payment_ratio × group interactions
    min_samples_leaf=30,    # finer splits with expanded feature set
    l2_regularization=0.1,
    max_bins=255,
    class_weight={0: 1, 1: 120},  # v0.13.0: increased from 75 to improve recall
    random_state=42,
)

# v0.17.0: Monotone constraints — features with known risk direction.
# Negative = higher value → lower risk (risk-decreasing)
# Positive = higher value → higher risk (risk-increasing)
# 0 = no constraint (unknown direction or categorical)
EW_MONOTONE_MAP: dict[str, int] = {
    # Payment behaviour: paying is good
    "payment_ratio": -1,
    "payment_ratio_lag1": -1,
    "payment_ratio_lag2": -1,
    "payment_ratio_lag3": -1,
    "payment_ratio_lag4": -1,
    "payment_ratio_lag5": -1,
    "payment_ratio_6m": -1,
    "payment_ratio_vs_6m": -1,     # paying above 6m average = lower risk
    "payment_ratio_deviation": -1, # paying above peers = lower risk
    "positive_pay_streak": -1,     # longer streak = lower risk
    "group_peer_rank": -1,         # higher rank (better payer vs peers) = lower risk
    "group_payment_ratio_min": -1, # higher group floor = lower risk
    "excess_payment_proxy": -1,    # excess payment = lower risk
    # Missed payments are bad
    "no_payment_flag": 1,
    "no_payment_flag_lag1": 1,
    "no_payment_flag_lag2": 1,
    "no_payment_flag_lag3": 1,
    "no_payment_flag_lag4": 1,
    "no_payment_flag_lag5": 1,
    "consecutive_nonpay": 1,
    "no_payment_deviation": 1,     # missing more than peers = higher risk
    # POS delinquency is bad
    "pos_bucket": 1,
    "pos_dpd": 1,
    # Group / branch stress is bad
    "group_delinquency_rate": 1,
    "branch_overdue_rate": 1,
    "branch_nongroup_delinquency_rate": 1,
    "rm_portfolio_dpd_rate": 1,
    "payment_volatility_3m": 1,    # erratic payment = higher risk
    "group_payment_ratio_std": 1,  # high dispersion = one weak link = higher group risk
}


@dataclass
class EWModelArtifact:
    version: str
    obs_months: list[str]
    val_pair: list[str]
    test_pair: list[str]
    n_train: int
    n_val: int
    n_test: int
    pos_rate_train: float
    val_metrics: dict
    test_metrics: dict
    features: list[str]
    model_params: dict
    score_type: str = "calibrated"   # v0.20.0: 'raw' = uncalibrated score (rank tiers); old metadata files lack this field


def _hash_split(account_no: str) -> float:
    """Deterministic float in [0,1) from account number string."""
    return int(hashlib.md5(str(account_no).encode()).hexdigest(), 16) % 10000 / 10000.0


def _temporal_weights(obs_month_series: pd.Series, decay: float = 0.75) -> np.ndarray:
    """
    Exponential ramp: most-recent month gets weight 1.0, each prior month
    is multiplied by `decay`. Preserves relative class balance within each month.
    decay=0.80 → month T-1 has weight 0.80, T-2 has 0.64, etc.
    """
    months = sorted(obs_month_series.unique())
    n = len(months)
    month_weight = {m: decay ** (n - 1 - i) for i, m in enumerate(months)}
    return obs_month_series.map(month_weight).values.astype(float)


def _build_monotone_cst(available: list[str], cat_cols: list[str], num_cols: list[str]) -> list[int]:
    """
    Build ordered monotone constraint array matching ColumnTransformer output order.
    ColumnTransformer puts cat cols first, then num cols — match that order.
    Categorical features (state, branch) get 0 (no constraint: ordinal codes lack direction).
    """
    ordered = cat_cols + num_cols
    return [EW_MONOTONE_MAP.get(f, 0) for f in ordered]


def train(
    train_df: pd.DataFrame,
    val_df: pd.DataFrame,
    test_df: pd.DataFrame,
    version: str = "0.1.0",
    obs_months: Optional[list] = None,
    val_pair: Optional[list] = None,
    test_pair: Optional[list] = None,
    cal_fraction: float = 0.25,
    features: Optional[list] = None,
    label_col: str = EW_LABEL_COL,
    temporal_decay: float = 0.75,
    use_recent_month_cal: bool = True,
    hgbc_params: Optional[dict] = None,
    apply_monotone_cst: bool = True,
    calibrate: bool = True,
) -> tuple:
    # calibrate=False (v0.20.0, R1 recipe): fit on every training row, no calibration hold-out, no isotonic step;
    # the returned model's predict_proba is the raw HGBC score. calibrate=True is the unchanged v0.19.0 behaviour.
    features = features or EW_MODEL_FEATURES
    available = [f for f in features if f in train_df.columns]
    missing   = [f for f in features if f not in train_df.columns]
    if missing:
        print(f"  [MODEL] Features missing from data (will be skipped): {missing}")

    X_train = train_df[available].copy()
    y_train = train_df[label_col].values

    X_val  = val_df[available].copy()
    y_val  = val_df[label_col].values

    X_test = test_df[available].copy()
    y_test = test_df[label_col].values

    # v0.17.0: Calibration split — use most-recent training month (May-26) as calibration set.
    # Temporally aligns calibration distribution with deployment distribution.
    # Falls back to hash-based split if recent-month calibration has too few positives.
    cal_mask = None
    if not calibrate:
        fit_mask = np.ones(len(X_train), dtype=bool)
        cal_mask = np.zeros(len(X_train), dtype=bool)
        use_recent_month_cal = False
    if use_recent_month_cal and "obs_month" in train_df.columns:
        months_sorted = sorted(train_df["obs_month"].unique())
        recent_month = months_sorted[-1]  # most recent training month
        cal_mask_bool = train_df["obs_month"] == recent_month
        n_cal_pos = train_df.loc[cal_mask_bool, label_col].sum()
        if n_cal_pos >= 100:
            cal_mask = cal_mask_bool.values
            fit_mask = ~cal_mask_bool.values
            print(f"  [TRAIN] Calibration split: recent month {recent_month} ({cal_mask.sum():,} rows, {int(n_cal_pos)} positives)")
        else:
            print(f"  [TRAIN] Recent month has only {int(n_cal_pos)} positives → falling back to hash split")
            use_recent_month_cal = False

    if calibrate and (not use_recent_month_cal or cal_mask is None):
        if "account_no" in train_df.columns:
            splits = train_df["account_no"].apply(_hash_split)
            cal_mask = (splits < cal_fraction).values
            fit_mask = ~cal_mask
        else:
            n_cal  = int(len(X_train) * cal_fraction)
            cal_mask = np.zeros(len(X_train), dtype=bool)
            cal_mask[:n_cal] = True
            fit_mask = ~cal_mask

    X_fit = X_train[fit_mask]
    y_fit = y_train[fit_mask]
    X_cal = X_train[cal_mask]
    y_cal = y_train[cal_mask]

    print(f"  [TRAIN] fit={len(X_fit):,}  cal={len(X_cal):,}  val={len(X_val):,}  test={len(X_test):,}")
    print(f"  [TRAIN] pos rate: train={y_train.mean():.3%}  val={y_val.mean():.3%}  test={y_test.mean():.3%}")

    # Encode string columns — OrdinalEncoder handles unseen values at score time
    cat_cols = [c for c in available if not pd.api.types.is_numeric_dtype(X_fit[c])]
    num_cols = [c for c in available if c not in cat_cols]
    if cat_cols:
        print(f"  [TRAIN] Ordinal-encoding categorical columns: {cat_cols}")
    preprocessor = ColumnTransformer(
        transformers=[
            ("cat", OrdinalEncoder(handle_unknown="use_encoded_value", unknown_value=-1), cat_cols),
            ("num", "passthrough", num_cols),
        ],
        remainder="drop",
    ) if cat_cols else "passthrough"

    # v0.17.0: Monotone constraints — build ordered array matching ColumnTransformer output
    params = dict(hgbc_params or DEFAULT_HGBC_PARAMS)
    if apply_monotone_cst and cat_cols:
        monotone_cst = _build_monotone_cst(available, cat_cols, num_cols)
        params["monotonic_cst"] = monotone_cst
        n_constrained = sum(1 for c in monotone_cst if c != 0)
        print(f"  [TRAIN] Monotone constraints: {n_constrained}/{len(monotone_cst)} features constrained")
    elif apply_monotone_cst:
        # No cat cols — feature order is just available
        monotone_cst = [EW_MONOTONE_MAP.get(f, 0) for f in available]
        params["monotonic_cst"] = monotone_cst
        n_constrained = sum(1 for c in monotone_cst if c != 0)
        print(f"  [TRAIN] Monotone constraints: {n_constrained}/{len(monotone_cst)} features constrained")

    base = Pipeline([
        ("prep", preprocessor),
        ("clf",  HistGradientBoostingClassifier(**params)),
    ])

    # Temporal weighting: upweight recent months
    if "obs_month" in train_df.columns and temporal_decay < 1.0:
        all_weights = _temporal_weights(train_df["obs_month"], decay=temporal_decay)
        fit_weights  = all_weights[fit_mask]
        cal_weights  = all_weights[cal_mask]
        unique_months = sorted(train_df["obs_month"].unique())
        n = len(unique_months)
        weight_map = {m: round(temporal_decay ** (n - 1 - i), 4) for i, m in enumerate(unique_months)}
        print(f"  [TRAIN] Temporal weights (decay={temporal_decay}): {weight_map}")
    else:
        fit_weights = None
        cal_weights = None

    base.fit(X_fit, y_fit, clf__sample_weight=fit_weights)

    if calibrate:
        raw_cal = base.predict_proba(X_cal)[:, 1]
        isotonic = IsotonicRegression(out_of_bounds="clip")
        isotonic.fit(raw_cal, y_cal, sample_weight=cal_weights)
        calibrated = IsotonicCalibratedPipeline(base, isotonic)
    else:
        calibrated = RawScorePipeline(base)
        print("  [TRAIN] Raw score (no calibration): fit on all training rows, rank tiers apply")

    def _metrics(y_true, y_prob, y_pred=None):
        auc  = roc_auc_score(y_true, y_prob) if len(np.unique(y_true)) > 1 else float("nan")
        ap   = average_precision_score(y_true, y_prob) if len(np.unique(y_true)) > 1 else float("nan")
        return {"roc_auc": round(auc, 4), "avg_precision": round(ap, 4), "n": int(len(y_true)), "pos_rate": round(float(y_true.mean()), 4)}

    val_prob  = calibrated.predict_proba(X_val)[:, 1]
    test_prob = calibrated.predict_proba(X_test)[:, 1]
    val_m  = _metrics(y_val,  val_prob)
    test_m = _metrics(y_test, test_prob)

    print(f"  [EVAL] Val  AUC={val_m['roc_auc']}  AP={val_m['avg_precision']}")
    print(f"  [EVAL] Test AUC={test_m['roc_auc']}  AP={test_m['avg_precision']}")

    artifact = EWModelArtifact(
        version=version,
        obs_months=obs_months or [],
        val_pair=val_pair or [],
        test_pair=test_pair or [],
        n_train=len(X_train),
        n_val=len(X_val),
        n_test=len(X_test),
        pos_rate_train=round(float(y_train.mean()), 4),
        val_metrics=val_m,
        test_metrics=test_m,
        features=available,
        model_params={k: v for k, v in params.items() if k != "monotonic_cst"},
        score_type="calibrated" if calibrate else "raw",
    )
    return calibrated, artifact


def score(
    model,
    feature_df: pd.DataFrame,
    score_col: str = "ew_risk_score",
    rank_col: str = "ew_risk_rank",
    features: Optional[list] = None,
) -> pd.DataFrame:
    features = features or EW_MODEL_FEATURES
    available = [f for f in features if f in feature_df.columns]
    df = feature_df.copy()
    X = df[available]
    df[score_col] = model.predict_proba(X)[:, 1]
    df[rank_col]  = df[score_col].rank(ascending=False, method="first").astype(int)
    return df


def save_model(model, artifact: EWModelArtifact, registry_dir: Optional[Path] = None, overwrite: bool = False):
    reg = Path(registry_dir or EW_REGISTRY_DIR)
    ver_dir = reg / artifact.version
    if ver_dir.exists() and not overwrite:
        existing_meta = ver_dir / "metadata.json"
        if existing_meta.exists():
            print(f"  [REGISTRY] Version {artifact.version} already exists at {ver_dir} — skipping save.")
            return
    ver_dir.mkdir(parents=True, exist_ok=True)
    model_path = ver_dir / "model.joblib"
    meta_path  = ver_dir / "metadata.json"
    joblib.dump(model, model_path)
    meta_path.write_text(json.dumps(asdict(artifact), indent=2))
    print(f"  [REGISTRY] Saved v{artifact.version} -> {ver_dir}")


def load_model(version: str, registry_dir: Optional[Path] = None):
    reg = Path(registry_dir or EW_REGISTRY_DIR)
    ver_dir = reg / version
    model_path = ver_dir / "model.joblib"
    meta_path  = ver_dir / "metadata.json"
    if not model_path.exists():
        raise FileNotFoundError(f"EW model v{version} not found at {ver_dir}")
    model    = joblib.load(model_path)
    artifact = EWModelArtifact(**json.loads(meta_path.read_text()))
    print(f"  [REGISTRY] Loaded EW v{version}  test_AUC={artifact.test_metrics.get('roc_auc')}")
    return model, artifact


def precision_recall_at_k(y_true, y_prob, ks=None) -> list[dict]:
    ks = ks or [100, 500, 1000, 2000, 5000]
    order = np.argsort(y_prob)[::-1]
    y_sorted = np.array(y_true)[order]
    n_pos = y_sorted.sum()
    rows = []
    for k in ks:
        k = min(k, len(y_sorted))
        tp = y_sorted[:k].sum()
        rows.append({
            "k": k,
            "precision_at_k": round(float(tp / k), 4) if k > 0 else 0.0,
            "recall_at_k":    round(float(tp / n_pos), 4) if n_pos > 0 else 0.0,
        })
    return rows
