"""
Monitoring: PSI, KS drift, score distribution tracking, alert logic.

PSI ≥ 0.20  → ALERT: model retraining likely required
PSI 0.10-0.20 → WARNING: monitor closely
PSI < 0.10  → OK

KS statistic > 0.10 → WARNING on score distribution shift
"""

from __future__ import annotations

import warnings
from dataclasses import dataclass
from typing import Optional

import numpy as np
import pandas as pd
from scipy.stats import ks_2samp

from .config import MONITORING_CONFIG, MODEL_FEATURES


# ---------------------------------------------------------------------------
# PSI (Population Stability Index)
# ---------------------------------------------------------------------------
def _psi_single(
    expected: np.ndarray,
    actual:   np.ndarray,
    n_bins:   int = 10,
    epsilon:  float = 1e-4,
) -> float:
    """
    PSI = sum((actual% - expected%) * ln(actual% / expected%))

    expected: reference distribution (training)
    actual:   current batch distribution
    """
    bins = np.percentile(expected, np.linspace(0, 100, n_bins + 1))
    bins[0]  -= epsilon
    bins[-1] += epsilon
    bins = np.unique(bins)   # deduplicate if too many identical values

    e_counts, _ = np.histogram(expected, bins=bins)
    a_counts, _ = np.histogram(actual,   bins=bins)

    e_pct = np.maximum(e_counts, 1) / len(expected)
    a_pct = np.maximum(a_counts, 1) / len(actual)

    psi = np.sum((a_pct - e_pct) * np.log(a_pct / e_pct))
    return float(round(psi, 4))


def compute_psi(
    reference_df: pd.DataFrame,
    current_df:   pd.DataFrame,
    features:     list[str] | None = None,
    n_bins:       int = 10,
) -> pd.DataFrame:
    """
    Compute PSI for each feature in features list.

    Parameters
    ----------
    reference_df : Training snapshot dataframe (or any reference batch).
    current_df   : Current inference batch dataframe.
    features     : Feature columns to check. Defaults to MODEL_FEATURES.

    Returns
    -------
    DataFrame with columns: feature, psi, alert_level
    """
    feat_list = features or MODEL_FEATURES
    rows = []
    for feat in feat_list:
        if feat not in reference_df.columns or feat not in current_df.columns:
            rows.append({"feature": feat, "psi": None, "alert_level": "MISSING"})
            continue
        ref = pd.to_numeric(reference_df[feat], errors="coerce").dropna().values
        cur = pd.to_numeric(current_df[feat],   errors="coerce").dropna().values
        if len(ref) < 10 or len(cur) < 10:
            rows.append({"feature": feat, "psi": None, "alert_level": "INSUFFICIENT_DATA"})
            continue
        psi = _psi_single(ref, cur, n_bins=n_bins)
        alert = "OK"
        if psi >= MONITORING_CONFIG["psi_alert_threshold"]:
            alert = "ALERT"
        elif psi >= MONITORING_CONFIG["psi_warning_threshold"]:
            alert = "WARNING"
        rows.append({"feature": feat, "psi": psi, "alert_level": alert})
    result = pd.DataFrame(rows)
    n_alert = (result["alert_level"] == "ALERT").sum()
    n_warn  = (result["alert_level"] == "WARNING").sum()
    if n_alert > 0:
        print(f"  [PSI] ALERT on {n_alert} features, WARNING on {n_warn} features")
        for _, row in result[result["alert_level"] == "ALERT"].iterrows():
            print(f"    [ALERT] {row['feature']}: PSI={row['psi']}")
    elif n_warn > 0:
        print(f"  [PSI] OK  (WARNING on {n_warn} features)")
    else:
        print(f"  [PSI] All features OK")
    return result


# ---------------------------------------------------------------------------
# KS drift on score distribution
# ---------------------------------------------------------------------------
def score_ks_drift(
    reference_scores: np.ndarray,
    current_scores:   np.ndarray,
) -> dict:
    """
    Kolmogorov-Smirnov test between reference and current score distributions.
    High KS statistic means the model's scoring behavior has shifted.
    """
    stat, p_value = ks_2samp(reference_scores, current_scores)
    threshold = MONITORING_CONFIG["ks_drift_threshold"]
    alert = stat >= threshold
    return {
        "ks_statistic": round(float(stat), 4),
        "p_value":      round(float(p_value), 6),
        "alert":        alert,
        "note": (f"Score distribution shifted (KS={stat:.3f} ≥ {threshold})"
                 if alert else f"Score distribution stable (KS={stat:.3f})"),
    }


# ---------------------------------------------------------------------------
# Score distribution snapshot
# ---------------------------------------------------------------------------
def score_distribution_summary(
    scores: np.ndarray,
    label:  str = "current",
) -> dict:
    """Percentile summary of a score array for logging."""
    return {
        "label":  label,
        "n":      len(scores),
        "mean":   round(float(np.mean(scores)),   4),
        "median": round(float(np.median(scores)), 4),
        "std":    round(float(np.std(scores)),    4),
        "p10":    round(float(np.percentile(scores, 10)), 4),
        "p25":    round(float(np.percentile(scores, 25)), 4),
        "p75":    round(float(np.percentile(scores, 75)), 4),
        "p90":    round(float(np.percentile(scores, 90)), 4),
        "p95":    round(float(np.percentile(scores, 95)), 4),
    }


# ---------------------------------------------------------------------------
# Precision monitoring (when actuals are available)
# ---------------------------------------------------------------------------
def monitor_precision(
    y_true: np.ndarray,
    y_pred: np.ndarray,
    label:  str = "batch",
) -> dict:
    """
    Monitor precision on a completed batch (post-collection actuals).
    Alerts if precision falls below minimum threshold.
    """
    from .evaluation import confusion_matrix_stats, wilson_ci
    stats = confusion_matrix_stats(y_true, y_pred)
    prec  = stats["precision"]
    ci    = wilson_ci(prec, stats["TP"] + stats["FP"])
    min_prec = MONITORING_CONFIG["min_precision_alert"]
    alert = prec < min_prec
    result = {
        "label":       label,
        "precision":   prec,
        "precision_ci95": ci,
        "recall":      stats["recall"],
        "f1":          stats["f1"],
        "n":           stats["N"],
        "alert":       alert,
    }
    if alert:
        print(f"  [MONITOR] ALERT: precision {prec:.3f} < threshold {min_prec:.3f} on {label}")
    return result


# ---------------------------------------------------------------------------
# Full monitoring run
# ---------------------------------------------------------------------------
@dataclass
class MonitoringReport:
    batch_month:     str
    n_accounts:      int
    psi_summary:     dict   # {n_alert, n_warning, features_alerted}
    score_dist:      dict
    ks_drift:        dict | None
    precision_check: dict | None
    overall_status:  str    # "OK" | "WARNING" | "ALERT"


def run_monitoring(
    reference_df:      pd.DataFrame,
    current_df:        pd.DataFrame,
    current_scores:    np.ndarray,
    reference_scores:  np.ndarray | None = None,
    y_true:            np.ndarray | None = None,
    y_pred:            np.ndarray | None = None,
    batch_month:       str = "",
) -> MonitoringReport:
    """
    Full monitoring run for one inference batch.

    Parameters
    ----------
    reference_df     : Training-time feature dataframe (reference).
    current_df       : Current batch feature dataframe.
    current_scores   : Probability scores for current batch.
    reference_scores : Training-time scores (for KS drift). Optional.
    y_true / y_pred  : Actuals and predictions if available (post-collection). Optional.
    batch_month      : "YYYY-MM" for logging.
    """
    psi_df = compute_psi(reference_df, current_df)
    n_alert = int((psi_df["alert_level"] == "ALERT").sum())
    n_warn  = int((psi_df["alert_level"] == "WARNING").sum())

    score_dist = score_distribution_summary(current_scores, label=batch_month)

    ks_result = None
    if reference_scores is not None:
        ks_result = score_ks_drift(reference_scores, current_scores)

    prec_result = None
    if y_true is not None and y_pred is not None:
        prec_result = monitor_precision(y_true, y_pred, label=batch_month)

    # Overall status
    status = "OK"
    if n_alert > 0:
        status = "ALERT"
    elif n_warn > 0 or (ks_result and ks_result["alert"]):
        status = "WARNING"
    if prec_result and prec_result.get("alert"):
        status = "ALERT"

    report = MonitoringReport(
        batch_month=batch_month,
        n_accounts=len(current_df),
        psi_summary={"n_alert": n_alert, "n_warning": n_warn,
                     "features_alerted": psi_df[psi_df["alert_level"] == "ALERT"]["feature"].tolist()},
        score_dist=score_dist,
        ks_drift=ks_result,
        precision_check=prec_result,
        overall_status=status,
    )
    print(f"  [MONITOR] Batch={batch_month}  N={len(current_df):,}  Status={status}")
    return report
