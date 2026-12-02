"""
Monitoring: PSI, KS drift, score distribution tracking, calibration tracking, and a
retrain/rollback decision function.

The PSI/KS/distribution/precision pieces are the same pattern already proven in
score001/monitoring.py (built and tested there, never applied to score002 or published
before this), adapted to this package's own feature list and PSI thresholds
(EW_PSI_ALERT/EW_PSI_WARNING in config.py, previously unused dead constants).

PSI >= 0.20  -> ALERT: retraining likely required
PSI 0.10-0.20 -> WARNING: monitor closely
PSI < 0.10   -> OK

KS statistic > 0.10 -> WARNING on score distribution shift

The calibration-degradation and retrain/rollback pieces are new: they generalize what
ROLLING_VALIDATION.md did by hand (comparing a calibrator's predicted probability to the
realized outcome rate across 3 cycles) into a reusable, repeatable function, and turn
that plus PSI/KS into an explicit decision rather than leaving it to manual inspection.

No scheduler is included: this module is built to be called once a month by whatever
already orchestrates scoring, not to call itself.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Optional

import numpy as np
import pandas as pd
from scipy.stats import ks_2samp

from score002.config import EW_MODEL_FEATURES, EW_PSI_ALERT, EW_PSI_WARNING


# ---------------------------------------------------------------------------
# PSI (Population Stability Index)
# ---------------------------------------------------------------------------
def _psi_single(expected: np.ndarray, actual: np.ndarray, n_bins: int = 10, epsilon: float = 1e-4) -> float:
    """
    PSI = sum((actual% - expected%) * ln(actual% / expected%))

    expected: reference distribution (training, or a prior month)
    actual:   current batch distribution
    """
    bins = np.percentile(expected, np.linspace(0, 100, n_bins + 1))
    bins[0] -= epsilon
    bins[-1] += epsilon
    bins = np.unique(bins)

    e_counts, _ = np.histogram(expected, bins=bins)
    a_counts, _ = np.histogram(actual, bins=bins)

    e_pct = np.maximum(e_counts, 1) / len(expected)
    a_pct = np.maximum(a_counts, 1) / len(actual)

    return float(round(np.sum((a_pct - e_pct) * np.log(a_pct / e_pct)), 4))


def compute_psi(
    reference_df: pd.DataFrame,
    current_df: pd.DataFrame,
    features: Optional[list[str]] = None,
    n_bins: int = 10,
) -> pd.DataFrame:
    """
    Compute PSI for each feature in `features` (defaults to EW_MODEL_FEATURES).
    Returns a DataFrame with columns: feature, psi, alert_level.
    """
    feat_list = features or EW_MODEL_FEATURES
    rows = []
    for feat in feat_list:
        if feat not in reference_df.columns or feat not in current_df.columns:
            rows.append({"feature": feat, "psi": None, "alert_level": "MISSING"})
            continue
        ref = pd.to_numeric(reference_df[feat], errors="coerce").dropna().values
        cur = pd.to_numeric(current_df[feat], errors="coerce").dropna().values
        if len(ref) < 10 or len(cur) < 10:
            rows.append({"feature": feat, "psi": None, "alert_level": "INSUFFICIENT_DATA"})
            continue
        psi = _psi_single(ref, cur, n_bins=n_bins)
        alert = "ALERT" if psi >= EW_PSI_ALERT else "WARNING" if psi >= EW_PSI_WARNING else "OK"
        rows.append({"feature": feat, "psi": psi, "alert_level": alert})
    result = pd.DataFrame(rows)
    n_alert = (result["alert_level"] == "ALERT").sum()
    n_warn = (result["alert_level"] == "WARNING").sum()
    if n_alert > 0:
        print(f"  [PSI] ALERT on {n_alert} features, WARNING on {n_warn} features")
    elif n_warn > 0:
        print(f"  [PSI] OK  (WARNING on {n_warn} features)")
    else:
        print("  [PSI] All features OK")
    return result


# ---------------------------------------------------------------------------
# KS drift on score distribution
# ---------------------------------------------------------------------------
def score_ks_drift(reference_scores: np.ndarray, current_scores: np.ndarray, threshold: float = 0.10) -> dict:
    """Kolmogorov-Smirnov test between reference and current score distributions."""
    stat, p_value = ks_2samp(reference_scores, current_scores)
    alert = bool(stat >= threshold)
    return {
        "ks_statistic": round(float(stat), 4),
        "p_value": round(float(p_value), 6),
        "alert": alert,
        "note": (f"Score distribution shifted (KS={stat:.3f} >= {threshold})"
                 if alert else f"Score distribution stable (KS={stat:.3f})"),
    }


def score_distribution_summary(scores: np.ndarray, label: str = "current") -> dict:
    """Percentile summary of a score array, for logging."""
    return {
        "label": label, "n": len(scores),
        "mean": round(float(np.mean(scores)), 4), "median": round(float(np.median(scores)), 4),
        "std": round(float(np.std(scores)), 4),
        "p10": round(float(np.percentile(scores, 10)), 4),
        "p90": round(float(np.percentile(scores, 90)), 4),
    }


# ---------------------------------------------------------------------------
# Calibration degradation
# ---------------------------------------------------------------------------
def calibration_gap(calibrator, scores: np.ndarray, y_true: np.ndarray, n_bins: int = 10) -> dict:
    """
    Compares a fitted isotonic calibrator's predicted probability for a new batch against
    that batch's own realized outcome rate, bucketed into deciles of predicted probability.
    Generalizes what ROLLING_VALIDATION.md did by hand (one cycle at a time) into a
    reusable, repeatable check for any new month.
    """
    pred = calibrator.predict(scores)
    bins = np.unique(np.percentile(pred, np.linspace(0, 100, n_bins + 1)))
    gaps = []
    if len(bins) < 2:
        # predicted probabilities have no spread (e.g. a constant or near-constant
        # calibrator): treat the whole batch as one bin rather than silently skipping it.
        gaps.append(abs(y_true.mean() - pred.mean()))
    else:
        idx = np.clip(np.digitize(pred, bins[1:-1]), 0, len(bins) - 2)
        for b in range(len(bins) - 1):
            m = idx == b
            if not m.any():
                continue
            gaps.append(abs(y_true[m].mean() - pred[m].mean()))
    max_gap = float(max(gaps)) if gaps else float("nan")
    mean_gap = float(np.mean(gaps)) if gaps else float("nan")
    return {
        "mean_gap": round(mean_gap, 4),
        "max_gap": round(max_gap, 4),
        "n_bins_checked": len(gaps),
        "alert": max_gap > 0.10 if gaps else False,
    }


# ---------------------------------------------------------------------------
# Full monitoring run
# ---------------------------------------------------------------------------
@dataclass
class MonitoringReport:
    batch_month: str
    n_accounts: int
    psi_summary: dict
    score_dist: dict
    ks_drift: Optional[dict]
    calibration: Optional[dict]
    overall_status: str  # "OK" | "WARNING" | "ALERT"


def run_monitoring(
    reference_df: pd.DataFrame,
    current_df: pd.DataFrame,
    current_scores: np.ndarray,
    reference_scores: Optional[np.ndarray] = None,
    calibrator=None,
    y_true: Optional[np.ndarray] = None,
    batch_month: str = "",
) -> MonitoringReport:
    """Full monitoring run for one scoring batch."""
    psi_df = compute_psi(reference_df, current_df)
    n_alert = int((psi_df["alert_level"] == "ALERT").sum())
    n_warn = int((psi_df["alert_level"] == "WARNING").sum())

    score_dist = score_distribution_summary(current_scores, label=batch_month)

    ks_result = score_ks_drift(reference_scores, current_scores) if reference_scores is not None else None

    cal_result = None
    if calibrator is not None and y_true is not None:
        cal_result = calibration_gap(calibrator, current_scores, y_true)

    status = "OK"
    if n_alert > 0:
        status = "ALERT"
    elif n_warn > 0 or (ks_result and ks_result["alert"]):
        status = "WARNING"
    if cal_result and cal_result.get("alert"):
        status = "ALERT"

    report = MonitoringReport(
        batch_month=batch_month, n_accounts=len(current_df),
        psi_summary={"n_alert": n_alert, "n_warning": n_warn,
                     "features_alerted": psi_df[psi_df["alert_level"] == "ALERT"]["feature"].tolist()},
        score_dist=score_dist, ks_drift=ks_result, calibration=cal_result, overall_status=status,
    )
    print(f"  [MONITOR] Batch={batch_month}  N={len(current_df):,}  Status={status}")
    return report


# ---------------------------------------------------------------------------
# Retrain / rollback decision
# ---------------------------------------------------------------------------
def retrain_decision(
    psi_n_alert: int,
    ks_alert: bool,
    calibration_alert: bool,
    band_precision_trend: Optional[list[float]] = None,
) -> str:
    """
    Returns "retrain", "rollback", or "ok" given this month's monitoring signals.

    This is decision logic only, not an automated trigger: nothing in this module calls
    a scheduler or kicks off a real retraining job. A real deployment would call this
    once a month and route the result to whoever owns that decision.

    - "rollback": the live model's own calibration has degraded (a calibration alert on
      its own is the strongest single signal something is wrong with the live scores
      themselves, not just the input population).
    - "retrain": feature drift (PSI) or score-distribution drift (KS) crossed alert
      level, or High-band precision has dropped for 3 consecutive months, meaning the
      model is still usable but the population it was trained on has moved on.
    - "ok": none of the above.
    """
    if calibration_alert:
        return "rollback"
    if psi_n_alert > 0 or ks_alert:
        return "retrain"
    if band_precision_trend and len(band_precision_trend) >= 3:
        last3 = band_precision_trend[-3:]
        if all(last3[i] > last3[i + 1] for i in range(len(last3) - 1)):
            return "retrain"
    return "ok"
