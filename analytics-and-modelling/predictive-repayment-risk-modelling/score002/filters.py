"""Pre-screen gate + cheap rule-based filters."""

from __future__ import annotations

import numpy as np
import pandas as pd


_GATE_CONDITIONS = [
    ("no_payment_flag",   "eq",  0,    0),
    ("no_payment_flag_lag1", "eq", 0,  0),
    ("no_payment_flag_lag2", "eq", 0,  0),
    ("consecutive_nonpay",  "eq",  0,   0),
    ("payment_ratio",       "gte", 0.80, 0.0),
    ("neft_fail_flag",      "eq",  0,   0),
    ("regime_change_flag",  "eq",  0,   0),

    ("pos_bucket",          "eq",  0,   0),
    ("pos_bucket_delta",    "lte", 0,   0.0),

    ("no_payment_flag_lag3", "eq", 0,  0),

    ("group_delinquency_rate", "lt", 0.20, 1.0),
    ("group_delinquency_rate_delta", "lte", 0.0, 1.0),
    ("group_any_b2plus",    "eq",  0,   1),

]

_OPS = {
    "eq":  lambda col, thr: col == thr,
    "gte": lambda col, thr: col >= thr,
    "gt":  lambda col, thr: col > thr,
    "lte": lambda col, thr: col <= thr,
    "lt":  lambda col, thr: col < thr,
}


def pre_screen_gate(df: pd.DataFrame) -> pd.Series:
    """Return a boolean Series: True = account is 'safe' and should be skipped."""
    safe = pd.Series(True, index=df.index)

    for col, op, threshold, missing_default in _GATE_CONDITIONS:
        if col in df.columns:
            values = df[col].fillna(missing_default)
        else:
            values = pd.Series(missing_default, index=df.index)
        safe &= _OPS[op](values, threshold)

    streak  = df.get("positive_pay_streak",  pd.Series(0,   index=df.index)).fillna(0)
    ratio6m = df.get("payment_ratio_6m",     pd.Series(0.0, index=df.index)).fillna(0.0)
    has_positive_history = (streak >= 2) & (ratio6m >= 0.90)
    safe &= has_positive_history

    return safe


def pre_screen_report(df: pd.DataFrame, safe_mask: pd.Series,
                      label_col: str = "label") -> None:
    """Print gate statistics: coverage, FN rate, defaulter leakage."""
    n_total   = len(df)
    n_safe    = int(safe_mask.sum())
    n_ambig   = n_total - n_safe
    pct_safe  = n_safe / max(n_total, 1)

    print(f"\n  === Pre-screen Gate ===")
    print(f"  Total B0 accounts : {n_total:>8,}")
    print(f"  Safe (skip model) : {n_safe:>8,}  ({pct_safe:.1%}) to auto Low Risk")
    print(f"  Ambiguous (score) : {n_ambig:>8,}  ({1-pct_safe:.1%}) to enter pipeline")

    if label_col in df.columns:
        labels     = df[label_col]
        n_def      = int(labels.sum())
        def_safe   = int(labels[safe_mask].sum())
        def_ambig  = int(labels[~safe_mask].sum())
        fn_rate    = def_safe / max(n_def, 1)
        print(f"\n  Defaulter split:")
        print(f"    Defaulters in safe bucket  : {def_safe:>5,}  ({fn_rate:.2%} of all defaulters - gate FN rate)")
        print(f"    Defaulters in scored bucket: {def_ambig:>5,}  ({def_ambig/max(n_def,1):.2%})")
        if fn_rate > 0.05:
            print(f"  WARNING: gate FN rate {fn_rate:.2%} exceeds 5% - consider tightening conditions")
        else:
            print(f"  Gate FN rate {fn_rate:.2%} - acceptable")


FILTERS = [

    {
        "name":        "zero_payment",
        "type":        "hard_up",
        "target_band": "High Risk",
        "description": "no_payment_flag=1 AND payment_ratio<=0.02 - paid essentially nothing",
        "condition":   lambda df: (
            df.get("no_payment_flag", pd.Series(0, index=df.index)).fillna(0).astype(int) == 1
        ) & (
            df.get("payment_ratio", pd.Series(1.0, index=df.index)).fillna(1.0) <= 0.02
        ),
    },

    {
        "name":        "multi_miss_streak",
        "type":        "hard_up",
        "target_band": "High Risk",
        "description": "consecutive_nonpay >= 3 - missed 3+ months while still DPD=0",
        "condition":   lambda df: (
            df.get("consecutive_nonpay", pd.Series(0, index=df.index)).fillna(0) >= 3
        ),
    },

    {
        "name":        "regime_change_silent",
        "type":        "hard_up",
        "target_band": "High Risk",
        "description": "regime_change_flag=1 - stable payer (2+ months paid) suddenly missed; "
                       "silent first-time defaulter trigger",
        "condition":   lambda df: (
            df.get("regime_change_flag", pd.Series(0, index=df.index)).fillna(0).astype(int) == 1
        ),
    },


    {
        "name":        "group_collapse",
        "type":        "soft_up",
        "description": "group_delinquency_rate > 0.60 - majority of group in default; "
                       "social guarantee near breakdown",
        "condition":   lambda df: (
            df.get("group_delinquency_rate", pd.Series(0.0, index=df.index)).fillna(0.0) > 0.60
        ),
    },

    {
        "name":        "neft_fail_plus_miss",
        "type":        "soft_up",
        "description": "neft_fail_flag=1 AND no_payment_flag_lag1=1 - payment attempted and "
                       "failed + missed prior month; imminent default signal",
        "condition":   lambda df: (
            df.get("neft_fail_flag", pd.Series(0, index=df.index)).fillna(0).astype(int) == 1
        ) & (
            df.get("no_payment_flag_lag1", pd.Series(0, index=df.index)).fillna(0).astype(int) == 1
        ),
    },

    {
        "name":        "terminal_underpay",
        "type":        "soft_up",
        "description": "terminal_stage_flag=1 AND payment_ratio < 0.50 - near loan end, "
                       "paying less than half demand; balloon default risk",
        "condition":   lambda df: (
            df.get("terminal_stage_flag", pd.Series(0, index=df.index)).fillna(0).astype(int) == 1
        ) & (
            df.get("payment_ratio", pd.Series(1.0, index=df.index)).fillna(1.0) < 0.50
        ),
    },

    {
        "name":        "sharp_payment_drop",
        "type":        "soft_up",
        "description": "payment_ratio_vs_6m < -0.30 - current payment ratio dropped >30pp "
                       "below 6-month weighted average; sharp deterioration",
        "condition":   lambda df: (
            df.get("payment_ratio_vs_6m", pd.Series(0.0, index=df.index)).fillna(0.0) < -0.30
        ),
    },

    {
        "name":        "group_delinquency_acceleration",
        "type":        "soft_up",
        "description": "group_delinquency_rate_delta2 > 0.10 - group stress accelerating "
                       "(second derivative); contagion building fast",
        "condition":   lambda df: (
            df.get("group_delinquency_rate_delta2", pd.Series(0.0, index=df.index)).fillna(0.0) > 0.10
        ),
    },


    {
        "name":        "consistent_strong_payer",
        "type":        "hard_down",
        "target_band": "Low Risk",
        "description": "positive_pay_streak >= 4 AND payment_ratio >= 0.95 AND "
                       "excess_payment_proxy > 0 - 4+ months of full payments, "
                       "currently overpaying; financially healthy",
        "condition":   lambda df: (
            df.get("positive_pay_streak", pd.Series(0, index=df.index)).fillna(0) >= 4
        ) & (
            df.get("payment_ratio", pd.Series(0.0, index=df.index)).fillna(0.0) >= 0.95
        ) & (
            df.get("excess_payment_proxy", pd.Series(0, index=df.index)).fillna(0) > 0
        ),
    },


    {
        "name":        "pos_recovery",
        "type":        "soft_down",
        "description": "pos_bucket_delta < 0 AND payment_ratio >= 0.85 - POS bucket improved "
                       "(e.g., B1+toB0) AND paying well this month; account recovering",
        "condition":   lambda df: (
            df.get("pos_bucket_delta", pd.Series(0.0, index=df.index)).fillna(0.0) < 0
        ) & (
            df.get("payment_ratio", pd.Series(0.0, index=df.index)).fillna(0.0) >= 0.85
        ),
    },

    {
        "name":        "stable_low_volatility",
        "type":        "soft_down",
        "description": "payment_regime == 1 (STABLE_PAY) AND payment_volatility_3m < 0.10 - "
                       "stable regime with very consistent payment history",
        "condition":   lambda df: (
            df.get("payment_regime", pd.Series(-1, index=df.index)).fillna(-1).astype(int) == 1
        ) & (
            df.get("payment_volatility_3m", pd.Series(1.0, index=df.index)).fillna(1.0) < 0.10
        ),
    },
]

_BAND_ORDER = {"Low Risk": 0, "Medium Risk": 1, "High Risk": 2}
_BAND_FROM_ORDER = {v: k for k, v in _BAND_ORDER.items()}


def apply_filters(
    df: pd.DataFrame,
    band_col: str = "risk_band",
) -> tuple[pd.Series, pd.Series]:
    """Apply all cheap filters to a scored DataFrame."""
    band    = df[band_col].copy()
    applied = pd.Series("none", index=df.index)

    band_num = band.map(_BAND_ORDER).fillna(1).astype(int)

    for filter_type in ("hard_up", "soft_up", "hard_down", "soft_down"):
        for flt in FILTERS:
            if flt["type"] != filter_type:
                continue
            try:
                mask = flt["condition"](df).fillna(False)
            except Exception:
                continue

            if filter_type == "hard_up":
                apply_mask = mask & (band != "High Risk")
                band_num[apply_mask]  = _BAND_ORDER["High Risk"]
                applied[apply_mask]   = flt["name"]

            elif filter_type == "soft_up":
                apply_mask = mask & (band != "High Risk")
                band_num[apply_mask]  = (band_num[apply_mask] + 1).clip(upper=2)
                applied[apply_mask]   = flt["name"]

            elif filter_type == "hard_down":
                apply_mask = mask & (band != "Low Risk") & ~applied.str.startswith("zero_payment") \
                             & ~applied.str.startswith("multi_miss") & ~applied.str.startswith("regime_change")
                band_num[apply_mask]  = _BAND_ORDER["Low Risk"]
                applied[apply_mask]   = flt["name"]

            elif filter_type == "soft_down":
                already_up = ~applied.isin(["none", "pos_recovery", "stable_low_volatility"])
                apply_mask = mask & ~already_up
                band_num[apply_mask]  = (band_num[apply_mask] - 1).clip(lower=0)
                applied[apply_mask]   = flt["name"]

    risk_band = band_num.map(_BAND_FROM_ORDER)
    return risk_band, applied


def filter_report(
    df: pd.DataFrame,
    original_band: pd.Series,
    updated_band: pd.Series,
    filter_applied: pd.Series,
    label_col: str = "label",
) -> pd.DataFrame:
    """Print and return a per-filter impact report."""
    rows = []
    for flt in FILTERS:
        fname = flt["name"]
        ftype = flt["type"]
        moved = filter_applied == fname
        n     = int(moved.sum())
        if n == 0:
            rows.append({"filter": fname, "type": ftype, "n_moved": 0,
                         "n_defaulters": 0, "precision": float("nan"),
                         "from_band": "-", "to_band": "-"})
            continue
        from_band = original_band[moved].mode().iloc[0] if moved.sum() > 0 else "-"
        to_band   = updated_band[moved].mode().iloc[0]  if moved.sum() > 0 else "-"
        n_def = int(df.loc[moved, label_col].sum()) if label_col in df.columns else 0
        prec  = n_def / max(n, 1)
        rows.append({
            "filter":       fname,
            "type":         ftype,
            "n_moved":      n,
            "n_defaulters": n_def,
            "precision":    round(prec, 3),
            "from_band":    from_band,
            "to_band":      to_band,
        })

    rpt = pd.DataFrame(rows).sort_values(["type", "n_moved"], ascending=[True, False])
    print("\n  === Cheap Filter Impact Report ===")
    print(f"  {'Filter':<35} {'Type':<12} {'Moved':>6}  {'Defaulters':>10}  {'Prec':>6}  {'From':>14} to {'To'}")
    for _, r in rpt.iterrows():
        print(f"  {r['filter']:<35} {r['type']:<12} {r['n_moved']:>6,}  "
              f"{r['n_defaulters']:>10,}  {r['precision']:>6.3f}  "
              f"{r['from_band']:>14} to {r['to_band']}")
    return rpt
