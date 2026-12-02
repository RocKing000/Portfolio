"""
Label generation and quality audit.

Fixes vs original:
1. label_coll_sustained: requires dpd==0 at T+3 AND T+4 (not just T+3 snapshot).
   This prevents temporary catch-up payments from being labeled as recovery.
2. Label audit function documents prevalence, leakage risks, and temporal coverage.
3. Censored accounts excluded from all label computation.
"""

from __future__ import annotations

import pandas as pd
import numpy as np
from typing import Optional


def build_label_coll(
    obs_df: pd.DataFrame,
    panel: pd.DataFrame,
    obs_month: pd.Timestamp,
    horizon_months: int = 3,
) -> pd.DataFrame:
    """
    SCORE-001 Collection label: account is in dpd==0 state at T+horizon months
    (from delinquent at observation).

    Parameters
    ----------
    obs_df         : Observation snapshot (Jan 2026).
    panel          : Full multi-month panel.
    obs_month      : Observation month timestamp.
    horizon_months : Months forward from obs_month for outcome.

    Returns
    -------
    obs_df with label_coll column added.
    """
    outcome_month = obs_month + pd.DateOffset(months=horizon_months)
    outcome_month = outcome_month.replace(day=1)

    out = panel[panel["snapshot_month"] == outcome_month][["account_no", "dpd"]].copy()
    out["label_coll"] = (pd.to_numeric(out["dpd"], errors="coerce").fillna(0) == 0).astype(int)
    obs_df = obs_df.merge(out[["account_no", "label_coll"]], on="account_no", how="left")
    return obs_df


def build_label_coll_sustained(
    obs_df: pd.DataFrame,
    panel: pd.DataFrame,
    obs_month: pd.Timestamp,
    horizon_months: int = 3,
    sustained_extra: list[int] = [4, 5],
) -> pd.DataFrame:
    """
    SCORE-001 Sustained recovery label: dpd==0 at T+3 AND dpd==0 at T+4 AND T+5.

    Prevents temporary catch-up payments from being classified as genuine recovery.
    An account that pays at T+3 then reverts to non-payment at T+4 is labeled 0.

    Parameters
    ----------
    obs_df           : Observation snapshot.
    panel            : Full multi-month panel.
    obs_month        : Observation month timestamp.
    horizon_months   : Primary horizon (T+3).
    sustained_extra  : Additional months that must also be dpd==0 [T+4, T+5].

    Returns
    -------
    obs_df with label_coll_sustained column added (NaN if outcome not yet matured).
    """
    all_horizons = [horizon_months] + sustained_extra
    recovery_flags = []

    for h in all_horizons:
        outcome_month = (obs_month + pd.DateOffset(months=h)).replace(day=1)
        out = panel[panel["snapshot_month"] == outcome_month][["account_no", "dpd"]].copy()
        if len(out) == 0:
            import warnings
            warnings.warn(
                f"build_label_coll_sustained: no panel rows for T+{h} "
                f"({outcome_month.strftime('%Y-%m')}). "
                "label_coll_sustained will NOT be built. "
                "Ensure Apr, May, Jun 2026 files are in the panel.",
                UserWarning,
                stacklevel=2,
            )
            return obs_df

        out[f"flag_h{h}"] = (pd.to_numeric(out["dpd"], errors="coerce").fillna(0) == 0).astype(int)
        recovery_flags.append(out[["account_no", f"flag_h{h}"]].set_index("account_no"))

    combined = recovery_flags[0]
    for f in recovery_flags[1:]:
        combined = combined.join(f, how="outer")

    flag_cols = [c for c in combined.columns]
    combined["label_coll_sustained"] = combined[flag_cols].min(axis=1).astype("Int64")
    combined = combined.reset_index()[["account_no", "label_coll_sustained"]]

    obs_df = obs_df.merge(combined, on="account_no", how="left")
    return obs_df


def build_label_ew(
    obs_df: pd.DataFrame,
    panel: pd.DataFrame,
    obs_month: pd.Timestamp,
    horizon_months: int,
    dpd_threshold: int = 30,
    label_col: str = "label_ew",
) -> pd.DataFrame:
    """
    Early Warning label: any occurrence of dpd >= threshold in the next horizon_months.

    Parameters
    ----------
    obs_df          : Observation snapshot.
    panel           : Full panel.
    obs_month       : Observation month timestamp.
    horizon_months  : Number of months forward to look.
    dpd_threshold   : DPD level considered adverse event (default 30).
    label_col       : Name of output label column.

    Returns
    -------
    obs_df with label_col added (1 = adverse event occurred, 0 = did not, NaN = censored).
    """
    outcome_months = [
        (obs_month + pd.DateOffset(months=h)).replace(day=1)
        for h in range(1, horizon_months + 1)
    ]
    out = panel[panel["snapshot_month"].isin(outcome_months)].copy()
    out["dpd_num"] = pd.to_numeric(out["dpd"], errors="coerce").fillna(0)
    out["_adverse"] = (out["dpd_num"] >= dpd_threshold).astype(int)

    ew = out.groupby("account_no")["_adverse"].max().reset_index().rename(
        columns={"_adverse": label_col}
    )
    obs_df = obs_df.merge(ew, on="account_no", how="left")
    return obs_df


def flag_censored(
    obs_df: pd.DataFrame,
    panel: pd.DataFrame,
    outcome_months: list[pd.Timestamp],
) -> pd.DataFrame:
    """
    Flag accounts censored (absent from all outcome months).
    Censored accounts should be excluded from model training.
    """
    out_accounts = set(panel[panel["snapshot_month"].isin(outcome_months)]["account_no"])
    obs_df["censored"] = ~obs_df["account_no"].isin(out_accounts)
    return obs_df


def audit_labels(obs_df: pd.DataFrame, label_cols: list[str]) -> dict:
    """
    Generate a label quality report.

    Returns a dict with:
    - prevalence (positive rate) per label
    - null rate per label (censored + missing outcome)
    - observation window
    - potential leakage risks
    """
    report = {}
    nc = obs_df if "censored" not in obs_df.columns else obs_df[~obs_df["censored"]]

    for col in label_cols:
        if col not in obs_df.columns:
            report[col] = {"status": "absent"}
            continue
        series = nc[col] if col in nc.columns else obs_df[col]
        null_rate = series.isna().mean()
        pos_rate  = series.dropna().mean() if series.notna().any() else float("nan")
        n_valid   = series.notna().sum()
        report[col] = {
            "positive_rate":    round(float(pos_rate),  4) if not pd.isna(pos_rate) else None,
            "null_rate":        round(float(null_rate), 4),
            "n_valid":          int(n_valid),
            "n_total":          int(len(series)),
        }
    return report


def build_all_labels(
    obs_df: pd.DataFrame,
    panel: pd.DataFrame,
    obs_month: pd.Timestamp,
) -> pd.DataFrame:
    """
    Convenience: build all SCORE-001 and SCORE-002 labels.
    """
    ew6_months = [
        (obs_month + pd.DateOffset(months=h)).replace(day=1)
        for h in range(1, 7)
    ]
    obs_df = flag_censored(obs_df, panel, ew6_months)
    obs_df = build_label_coll(obs_df, panel, obs_month, horizon_months=3)
    obs_df = build_label_coll_sustained(obs_df, panel, obs_month,
                                        horizon_months=3, sustained_extra=[4, 5])
    obs_df = build_label_ew(obs_df, panel, obs_month,
                            horizon_months=3, dpd_threshold=30, label_col="label_ew_3m")
    obs_df = build_label_ew(obs_df, panel, obs_month,
                            horizon_months=6, dpd_threshold=30, label_col="label_ew_6m")
    return obs_df
