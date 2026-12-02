"""
Evaluation framework: confusion matrix, cost sensitivity, Wilson CIs, McNemar, lift.

Produces reports that are saved locally (not logged with PII).
All account-level results stay in local project files.
"""

from __future__ import annotations

import math
from typing import Optional

import numpy as np
import pandas as pd
from scipy.stats import chi2


# ---------------------------------------------------------------------------
# Confusion matrix + core metrics
# ---------------------------------------------------------------------------
def confusion_matrix_stats(
    y_true: np.ndarray,
    y_pred: np.ndarray,
) -> dict:
    tp = int(((y_true == 1) & (y_pred == 1)).sum())
    fp = int(((y_true == 0) & (y_pred == 1)).sum())
    fn = int(((y_true == 1) & (y_pred == 0)).sum())
    tn = int(((y_true == 0) & (y_pred == 0)).sum())
    n  = tp + fp + fn + tn

    precision = tp / (tp + fp) if (tp + fp) > 0 else 0.0
    recall    = tp / (tp + fn) if (tp + fn) > 0 else 0.0
    f1        = (2 * precision * recall / (precision + recall)
                 if (precision + recall) > 0 else 0.0)
    accuracy  = (tp + tn) / n if n > 0 else 0.0

    return {
        "TP": tp, "FP": fp, "FN": fn, "TN": tn, "N": n,
        "precision": round(precision, 4),
        "recall":    round(recall,    4),
        "f1":        round(f1,        4),
        "accuracy":  round(accuracy,  4),
    }


# ---------------------------------------------------------------------------
# Wilson confidence intervals for proportions
# ---------------------------------------------------------------------------
def wilson_ci(p: float, n: int, z: float = 1.96) -> tuple[float, float]:
    """
    Wilson score confidence interval for a proportion.
    More reliable than normal approximation at extreme probabilities.
    """
    if n == 0:
        return (0.0, 1.0)
    denom  = 1 + z**2 / n
    centre = (p + z**2 / (2 * n)) / denom
    spread = z * math.sqrt(p * (1 - p) / n + z**2 / (4 * n**2)) / denom
    return (max(0.0, round(centre - spread, 4)),
            min(1.0, round(centre + spread, 4)))


def metrics_with_ci(y_true: np.ndarray, y_pred: np.ndarray) -> dict:
    """confusion_matrix_stats plus Wilson CIs on precision and recall."""
    stats = confusion_matrix_stats(y_true, y_pred)
    prec_ci = wilson_ci(stats["precision"], stats["TP"] + stats["FP"])
    rec_ci  = wilson_ci(stats["recall"],    stats["TP"] + stats["FN"])
    return {
        **stats,
        "precision_ci95": prec_ci,
        "recall_ci95":    rec_ci,
    }


# ---------------------------------------------------------------------------
# McNemar's test (correct population: where models DISAGREE)
# ---------------------------------------------------------------------------
def mcnemar_test(
    y_true: np.ndarray,
    pred_a: np.ndarray,
    pred_b: np.ndarray,
) -> dict:
    """
    McNemar's test on the DISAGREEMENT population.

    b = A correct, B wrong
    c = B correct, A wrong

    Runs only on rows where pred_a != pred_b.

    Returns chi2 statistic, p-value, b, c, and interpretation.
    """
    disagree = pred_a != pred_b
    yt  = y_true[disagree]
    pa  = pred_a[disagree]
    pb  = pred_b[disagree]

    b = int(((pa == yt) & (pb != yt)).sum())   # A right, B wrong
    c = int(((pb == yt) & (pa != yt)).sum())   # B right, A wrong

    if (b + c) == 0:
        return {"b": 0, "c": 0, "chi2": 0.0, "p_value": 1.0,
                "significant": False, "note": "No discordant pairs — models are identical on this population."}

    chi2_stat = (abs(b - c) - 1) ** 2 / (b + c)  # with continuity correction
    p_value   = float(1 - chi2.cdf(chi2_stat, df=1))
    return {
        "n_disagree":   int(disagree.sum()),
        "b":            b,
        "c":            c,
        "chi2":         round(chi2_stat, 4),
        "p_value":      round(p_value, 6),
        "significant":  p_value < 0.05,
        "note": (f"Significant: models differ (p={p_value:.3e})" if p_value < 0.05
                 else f"Not significant (p={p_value:.3f})"),
    }


# ---------------------------------------------------------------------------
# Cost sensitivity
# ---------------------------------------------------------------------------
def cost_sensitivity(
    y_true: np.ndarray,
    y_prob: np.ndarray,
    thresholds: list[float] | None = None,
    fn_fp_ratios: list[float] | None = None,
) -> pd.DataFrame:
    """
    Sweep thresholds and FN:FP cost ratios to find optimal operating points.

    FN cost = fn_mult * (actual non-payers missed)
    FP cost = 1 * (good payers unnecessarily contacted)
    Total = FP*1 + FN*fn_mult

    Returns DataFrame with threshold, FN:FP, total_cost, precision, recall.
    """
    if thresholds   is None: thresholds   = np.arange(0.1, 0.95, 0.05).tolist()
    if fn_fp_ratios is None: fn_fp_ratios = [1.0, 1.2, 2.0, 5.0, 10.0]

    rows = []
    for thr in thresholds:
        y_pred = (y_prob >= thr).astype(int)
        stats  = confusion_matrix_stats(y_true, y_pred)
        for ratio in fn_fp_ratios:
            cost = stats["FP"] * 1 + stats["FN"] * ratio
            rows.append({
                "threshold":   round(thr, 3),
                "fn_fp_ratio": ratio,
                "total_cost":  round(cost, 1),
                "precision":   stats["precision"],
                "recall":      stats["recall"],
                "f1":          stats["f1"],
                "TP":          stats["TP"],
                "FP":          stats["FP"],
                "FN":          stats["FN"],
                "TN":          stats["TN"],
            })
    return pd.DataFrame(rows)


def optimal_threshold(
    y_true: np.ndarray,
    y_prob: np.ndarray,
    fn_fp_ratio: float = 1.2,
) -> dict:
    """Return the threshold minimizing cost at the given FN:FP ratio."""
    df = cost_sensitivity(y_true, y_prob, fn_fp_ratios=[fn_fp_ratio])
    best = df.loc[df["total_cost"].idxmin()]
    return best.to_dict()


# ---------------------------------------------------------------------------
# Lift curve
# ---------------------------------------------------------------------------
def lift_table(
    y_true: np.ndarray,
    y_prob: np.ndarray,
    n_bins: int = 10,
) -> pd.DataFrame:
    """
    Rank accounts by score descending, bin into deciles, compute lift.

    Lift = (positive_rate_in_bin) / (overall_positive_rate)
    """
    df = pd.DataFrame({"label": y_true, "prob": y_prob})
    df = df.sort_values("prob", ascending=False).reset_index(drop=True)
    df["decile"] = pd.qcut(df.index, q=n_bins, labels=False) + 1

    overall_rate = df["label"].mean()
    rows = []
    for d in range(1, n_bins + 1):
        sub  = df[df["decile"] == d]
        rate = sub["label"].mean()
        rows.append({
            "decile":         d,
            "n":              len(sub),
            "positive_rate":  round(float(rate), 4),
            "lift":           round(float(rate / overall_rate), 3) if overall_rate > 0 else 0.0,
            "cumulative_recall": round(float(df["label"][:len(sub) * d].sum() / df["label"].sum()), 4),
        })
    return pd.DataFrame(rows)


# ---------------------------------------------------------------------------
# Full evaluation report
# ---------------------------------------------------------------------------
def evaluate_model(
    y_true: np.ndarray,
    y_prob: np.ndarray,
    y_pred_existing: Optional[np.ndarray] = None,
    threshold: float = 0.5,
    fn_fp_ratio: float = 1.2,
    label: str = "model",
) -> dict:
    """
    Full evaluation report for one model.
    If y_pred_existing provided, also runs McNemar comparison.

    Returns dict with all metrics.
    """
    y_pred = (y_prob >= threshold).astype(int)
    report = {
        "label":          label,
        "threshold":      threshold,
        "metrics":        metrics_with_ci(y_true, y_pred),
        "optimal_point":  optimal_threshold(y_true, y_prob, fn_fp_ratio=fn_fp_ratio),
        "lift_table":     lift_table(y_true, y_prob).to_dict("records"),
    }
    if y_pred_existing is not None:
        report["mcnemar"] = mcnemar_test(y_true, y_pred_existing, y_pred)
    return report
