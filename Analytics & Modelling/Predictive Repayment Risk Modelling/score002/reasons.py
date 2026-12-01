"""
Per-account reasons for the live (raw-score) early-warning model, built from the model's own exact SHAP
contribution decomposition (shap.TreeExplainer on the underlying HistGradientBoostingClassifier) rather than
hand-set thresholds. Used by run_scoring.py to add plain-language reason columns to High and Medium accounts in
the scoring output, and by the dashboard builder for the aggregate (never account-level) per-band driver view.

Only POSITIVE contributions (ones that pushed the score up, i.e. toward higher risk) are offered as reasons: a
feature with a strong but risk-REDUCING contribution (e.g. a healthy payment ratio) is not a reason the account
was flagged. If an account has no positive contributor worth naming, its reason falls back to a generic phrase.
"""
from __future__ import annotations
import numpy as np
import pandas as pd

# One short, plain-language phrase per live input: what it means when it pushes risk UP for this account.
# Column headers only; no thresholds or values are implied beyond what SHAP itself measured for that account.
FEATURE_REASON: dict[str, str] = {
    "balance":                           "a large outstanding balance",
    "loan_age_days":                     "where the loan sits in its lifecycle",
    "remaining_tenure_days":             "little remaining loan tenure",
    "payment_ratio":                     "a short payment this month",
    "payment_trend":                     "a falling payment ratio recently",
    "positive_pay_streak":               "a short recent on-time streak",
    "regime_duration":                   "a recent change in payment pattern",
    "group_size":                        "its borrower group's size",
    "group_delinquency_rate":            "a weak borrower group",
    "pos_bucket":                        "an overdue position in the bank's own system",
    "pos_dpd":                           "days overdue in the bank's own system",
    "branch_overdue_rate":               "a weak branch overdue rate",
    "rm_portfolio_dpd_rate":             "a weak relationship-manager portfolio",
    "state":                             "its location (state)",
    "branch":                            "its location (branch)",
    "pos_bucket_x_payment_ratio":        "overdue position combined with a weak payment ratio",
    "branch_relative_payment_ratio":     "paying worse than its branch average",
    "branch_overdue_rate_delta":         "a branch overdue rate that is rising",
    "payment_ratio_deviation":           "paying worse than its own borrower group",
    "rm_dpd_x_branch_relative":          "a weak manager portfolio combined with underperforming its branch",
    "branch_overdue_x_rm_recovery":      "a weak branch combined with a weak manager recovery rate",
    "group_payment_ratio_min":           "a very weak payer elsewhere in its group",
    "group_peer_rank":                   "ranking poorly within its borrower group",
    "branch_nongroup_delinquency_rate":  "a weak branch outside its own group",
    "payment_ratio_6m":                  "a weak payment record over the last 6 months",
    "payment_volatility_3m":             "an erratic payment pattern recently",
    "payment_ratio_vs_6m":               "a sharp drop versus its own recent average",
}
FALLBACK_REASON = "a combination of weaker signals, none dominant on its own"


def _unwrap(model_wrapper):
    """Return (sklearn Pipeline, underlying tree classifier) from a RawScorePipeline-style wrapper, or the object itself if already a Pipeline."""
    pipe = getattr(model_wrapper, "base_pipeline", model_wrapper)
    clf = pipe.named_steps["clf"]
    return pipe, clf


def shap_top_reasons(model_wrapper, X: pd.DataFrame, features: list[str], k: int = 3) -> list[str]:
    """
    One semicolon-joined reason string per row in X, using up to k of the strongest POSITIVE (risk-raising)
    SHAP contributions among `features`. Returns None (every row) if shap is not importable, so production
    scoring degrades gracefully rather than failing.
    """
    try:
        import shap
    except ImportError:
        return [None] * len(X)
    pipe, clf = _unwrap(model_wrapper)
    Xt = pipe.named_steps["prep"].transform(X[features])
    cols = [c.split("__")[-1] for c in pipe.named_steps["prep"].get_feature_names_out()]
    sv = np.asarray(shap.TreeExplainer(clf).shap_values(Xt, check_additivity=False))
    if sv.ndim == 3:
        sv = sv[:, :, 1]
    out = []
    for row in sv:
        order = np.argsort(-row)
        reasons = []
        for i in order[:k]:
            if row[i] <= 0:
                break
            label = FEATURE_REASON.get(cols[i])
            if label:
                reasons.append(label)
        out.append("; ".join(reasons) if reasons else FALLBACK_REASON)
    return out
