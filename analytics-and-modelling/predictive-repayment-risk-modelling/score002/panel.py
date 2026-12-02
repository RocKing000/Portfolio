"""
EW training panel construction.

Stacks multiple consecutive month pairs into a single training DataFrame.
Each row is one account at one observation month with its EW label.
"""

from __future__ import annotations

import sys
from pathlib import Path
from typing import Sequence

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).parent.parent))

from score001.features import run_feature_engineering
from score002.labels import build_label_ew
from score002.config import EW_DATA_MANIFEST, EW_LABEL_COL
from score002.pos_features import load_pos_features


# ---------------------------------------------------------------------------
# Internal helpers
# ---------------------------------------------------------------------------

def _load_and_engineer(
    month: str,
    _cache: dict[str, pd.DataFrame] | None = None,
) -> pd.DataFrame:
    if _cache is not None and month in _cache:
        return _cache[month]

    # Engineered panel store (data/panels, built once from the clean parquet): read it instead of the raw Excel.
    # try_load_panel returns None when the store is missing/stale (-> Excel fallback below) or disabled
    # (SCORE002_USE_PANEL_STORE=0); in store-only mode it raises instead of falling back.
    from score002.data_store.panel_store import try_load_panel
    stored = try_load_panel(month)
    if stored is not None:
        if _cache is not None:
            _cache[month] = stored
        return stored

    path = EW_DATA_MANIFEST[month]
    print(f"    Loading {path.name} ...")
    if path.suffix.lower() == ".xlsb":
        raw = pd.read_excel(path, engine="pyxlsb", sheet_name="Demand")
    else:
        raw = pd.read_excel(path)
    obs_date = pd.Timestamp(month + "-01") + pd.offsets.MonthEnd(0)
    eng = run_feature_engineering(
        raw,
        obs_date=obs_date,
        snap_month=month,
        validate=False,
        block_on_critical=False,
    )

    # Attach POS features (B0-B4+ bucket, NPA flag, DPD) — NaN when month not in POS_MANIFEST
    pos_df = load_pos_features(month)
    if pos_df is not None:
        eng = eng.merge(pos_df, on="account_no", how="left")
    else:
        eng["pos_bucket"]   = np.nan
        eng["pos_npa_flag"] = np.nan
        eng["pos_dpd"]      = np.nan

    if _cache is not None:
        _cache[month] = eng
    return eng


def _prev_month(month: str) -> str:
    """Return YYYY-MM string for the calendar month before `month`."""
    dt = pd.Timestamp(month + "-01") - pd.DateOffset(months=1)
    return dt.strftime("%Y-%m")


# Columns taken from a lag month and joined onto the observation DataFrame.
# v0.9.0: group_delinquency_rate and branch_overdue_rate added to enable delta features
# v0.11.0: dpd added — demand-file DPD lags are a POS-absent fallback signal
# v0.15.0: rm_portfolio_dpd_rate added for RM deterioration delta
# v0.17.0: no change to lag source cols (T-4/T-5 computed inline from manifest)
_LAG_SOURCE_COLS = [
    "payment_ratio", "partial_payment_flag", "no_payment_flag", "pos_bucket",
    "group_delinquency_rate", "branch_overdue_rate", "rm_portfolio_dpd_rate",
    "dpd",
]


def _attach_lag_features(
    obs: pd.DataFrame,
    eng_lag: pd.DataFrame | None,
    suffix: str,
) -> pd.DataFrame:
    """
    Left-join payment columns from eng_lag onto obs by account_no.

    Accounts present in obs but absent in eng_lag (new accounts, or month
    not in manifest) receive NaN — HGBC handles NaN natively.
    """
    rename_map = {c: f"{c}{suffix}" for c in _LAG_SOURCE_COLS}
    if eng_lag is None:
        for c in _LAG_SOURCE_COLS:
            obs[f"{c}{suffix}"] = np.nan
        return obs

    lag_df = (
        eng_lag[["account_no"] + _LAG_SOURCE_COLS]
        .rename(columns=rename_map)
    )
    return obs.merge(lag_df, on="account_no", how="left")


def attach_all_lag_features(
    obs: pd.DataFrame,
    month_t: str,
    _cache: dict[str, pd.DataFrame] | None = None,
) -> pd.DataFrame:
    """
    Attach T-1 through T-5 payment lag features plus derived trend signals.

    New columns added to obs:
      payment_ratio_lag1/lag2/lag3
      no_payment_flag_lag1/lag2/lag3/lag4/lag5
      payment_trend         (payment_ratio - payment_ratio_lag1; neg = deteriorating)
      consecutive_nonpay    (consecutive missed months ending at T-1; max=5)
      positive_pay_streak   (consecutive full-pay months ending at T-1; max=5)

    Months not in EW_DATA_MANIFEST produce NaN columns.
    Account-level left join on account_no — new accounts get NaN.
    """
    tm1 = _prev_month(month_t)
    tm1 = tm1 if tm1 in EW_DATA_MANIFEST else None

    tm2 = _prev_month(tm1) if tm1 else None
    tm2 = tm2 if tm2 and tm2 in EW_DATA_MANIFEST else None

    tm3 = _prev_month(tm2) if tm2 else None
    tm3 = tm3 if tm3 and tm3 in EW_DATA_MANIFEST else None

    # v0.17.0: T-4 and T-5 lags for extended history (12 months available)
    tm4 = _prev_month(tm3) if tm3 else None
    tm4 = tm4 if tm4 and tm4 in EW_DATA_MANIFEST else None

    tm5 = _prev_month(tm4) if tm4 else None
    tm5 = tm5 if tm5 and tm5 in EW_DATA_MANIFEST else None

    eng_tm1 = _load_and_engineer(tm1, _cache) if tm1 else None
    eng_tm2 = _load_and_engineer(tm2, _cache) if tm2 else None
    eng_tm3 = _load_and_engineer(tm3, _cache) if tm3 else None
    eng_tm4 = _load_and_engineer(tm4, _cache) if tm4 else None
    eng_tm5 = _load_and_engineer(tm5, _cache) if tm5 else None

    obs = _attach_lag_features(obs, eng_tm1, "_lag1")
    obs = _attach_lag_features(obs, eng_tm2, "_lag2")
    obs = _attach_lag_features(obs, eng_tm3, "_lag3")
    obs = _attach_lag_features(obs, eng_tm4, "_lag4")
    obs = _attach_lag_features(obs, eng_tm5, "_lag5")

    # payment_trend: negative value = deteriorating payment behaviour
    obs["payment_trend"] = obs["payment_ratio"] - obs["payment_ratio_lag1"]

    # consecutive_nonpay: consecutive prior months with no payment (max=5)
    npf1 = obs["no_payment_flag_lag1"]
    npf2 = obs["no_payment_flag_lag2"]
    npf3 = obs["no_payment_flag_lag3"]
    npf4 = obs["no_payment_flag_lag4"]
    npf5 = obs["no_payment_flag_lag5"]

    def _consec_nonpay(f1, f2, f3, f4, f5):
        c = np.zeros(len(f1))
        valid = ~f1.isna()
        c = np.where(~valid, np.nan, np.where(f1 == 0, 0.0, 1.0))
        c = np.where(valid & (f1 == 1) & (~f2.isna()) & (f2 == 1), 2.0, c)
        c = np.where(valid & (f1 == 1) & (~f2.isna()) & (f2 == 1) & (~f3.isna()) & (f3 == 1), 3.0, c)
        c = np.where(valid & (f1 == 1) & (~f2.isna()) & (f2 == 1) & (~f3.isna()) & (f3 == 1) & (~f4.isna()) & (f4 == 1), 4.0, c)
        c = np.where(valid & (f1 == 1) & (~f2.isna()) & (f2 == 1) & (~f3.isna()) & (f3 == 1) & (~f4.isna()) & (f4 == 1) & (~f5.isna()) & (f5 == 1), 5.0, c)
        return c

    obs["consecutive_nonpay"] = _consec_nonpay(npf1, npf2, npf3, npf4, npf5)

    # positive_pay_streak: consecutive full-pay months ending at T-1 (max=5)
    def _pos_streak(f1, f2, f3, f4, f5):
        c = np.zeros(len(f1))
        valid = ~f1.isna()
        c = np.where(~valid, np.nan, np.where(f1 == 1, 0.0, 1.0))
        c = np.where(valid & (f1 == 0) & (~f2.isna()) & (f2 == 0), 2.0, c)
        c = np.where(valid & (f1 == 0) & (~f2.isna()) & (f2 == 0) & (~f3.isna()) & (f3 == 0), 3.0, c)
        c = np.where(valid & (f1 == 0) & (~f2.isna()) & (f2 == 0) & (~f3.isna()) & (f3 == 0) & (~f4.isna()) & (f4 == 0), 4.0, c)
        c = np.where(valid & (f1 == 0) & (~f2.isna()) & (f2 == 0) & (~f3.isna()) & (f3 == 0) & (~f4.isna()) & (f4 == 0) & (~f5.isna()) & (f5 == 0), 5.0, c)
        return c

    obs["positive_pay_streak"] = _pos_streak(npf1, npf2, npf3, npf4, npf5)

    # v0.13.0: Payment regime features — computed from lag variables already in scope
    # payment_regime: identifies the regime the account was in at T-1 going into this month
    #   0=EARLY (loan < 90 days old — too new for reliable regime detection)
    #   1=STABLE_PAY (paid both lag1 and lag2 months)
    #   2=STABLE_NONPAY (missed both lag1 and lag2 months)
    #   3=VOLATILE (mixed pattern)
    # regime_change_flag: fires when a confirmed stable payer (lag1=paid, lag2=paid) suddenly
    #   misses this month — the primary FN silent-defaulter signature
    # regime_duration: months in the current regime (+1 to include current month)
    npf_cur  = obs["no_payment_flag"]
    early_mask   = obs["loan_age_days"].fillna(999) < 90
    stable_pay   = (npf1 == 0) & (npf2 == 0)
    stable_nonpay = (npf1 == 1) & (npf2 == 1)
    obs["payment_regime"] = np.where(
        early_mask, 0,
        np.where(stable_pay, 1,
            np.where(stable_nonpay, 2, 3)
        )
    ).astype(float)
    obs["regime_change_flag"] = (
        (npf_cur == 1) & (npf1 == 0) & (npf2 == 0)
    ).astype(int)
    obs["regime_duration"] = np.where(
        npf_cur == 0,
        obs["positive_pay_streak"].fillna(0) + 1,
        obs["consecutive_nonpay"].fillna(0) + 1,
    )

    # Interaction features
    obs["pos_bucket_x_no_payment"] = obs["pos_bucket"].fillna(0) * obs["no_payment_flag"]
    obs["streak_x_loan_age"] = (
        obs["positive_pay_streak"].fillna(0)
        * np.log1p(obs["loan_age_days"].fillna(0))
    )

    # v0.8.6: POS bucket transition — positive = moved to higher (worse) bucket vs last month
    # Accounts that just flipped B0→B1 this month carry stronger signal than stable B1 accounts
    obs["pos_bucket_delta"] = (
        obs["pos_bucket"].fillna(0) - obs["pos_bucket_lag1"].fillna(0)
    )

    # v0.8.6: B1-in-POS but still paying in demand — cross-system hidden stress signal
    # Low ratio (< 1) + high pos_bucket = paying something but POS shows overdue
    obs["pos_bucket_x_payment_ratio"] = (
        obs["pos_bucket"].fillna(0) * obs["payment_ratio"].fillna(1)
    )

    # v0.8.6: Account payment ratio relative to its branch average
    # Positive = paying better than branch peers; negative = worse than peers
    # Reduces geographic spillover where branch stress inflates individual scores
    branch_avg_pr = obs.groupby("branch")["payment_ratio"].transform("mean")
    obs["branch_relative_payment_ratio"] = obs["payment_ratio"].fillna(1) - branch_avg_pr.fillna(1)

    # v0.9.0: Group contagion delta — is the group getting WORSE this month vs last?
    # Causal path: rising group rate = peer contagion trigger (actionable via group intervention)
    # Stable high group rate = already priced in by level feature
    obs["group_delinquency_rate_delta"] = (
        obs["group_delinquency_rate"].fillna(0)
        - obs["group_delinquency_rate_lag1"].fillna(0)
    )

    # v0.9.0: Branch deterioration delta — is this branch getting worse this month?
    # Separates branches deteriorating NOW from chronically bad branches
    obs["branch_overdue_rate_delta"] = (
        obs["branch_overdue_rate"].fillna(0)
        - obs["branch_overdue_rate_lag1"].fillna(0)
    )

    # v0.15.0: RM deterioration delta — is the RM's portfolio getting worse this month?
    obs["rm_portfolio_dpd_rate_delta"] = (
        obs["rm_portfolio_dpd_rate"].fillna(0)
        - obs["rm_portfolio_dpd_rate_lag1"].fillna(0)
    )

    # v0.15.0: Peer deviation — account vs group peers (within observation month)
    group_mean_pr  = obs.groupby("group_id")["payment_ratio"].transform("mean")
    group_mean_npf = obs.groupby("group_id")["no_payment_flag"].transform("mean")
    obs["payment_ratio_deviation"] = obs["payment_ratio"].fillna(1) - group_mean_pr.fillna(1)
    obs["no_payment_deviation"]    = obs["no_payment_flag"].fillna(0) - group_mean_npf.fillna(0)

    # v0.15.0: Top SHAP cross-axis interaction (rank 1: A1×A4)
    obs["payment_ratio_x_group_delinquency"] = (
        obs["payment_ratio"].fillna(1) * obs["group_delinquency_rate"].fillna(0)
    )

    # v0.16.0: SHAP-validated cross-axis interactions (ranks 2–8)
    obs["payment_ratio_x_branch_relative"] = (
        obs["payment_ratio"].fillna(1) * obs["branch_relative_payment_ratio"].fillna(0)
    )
    obs["group_delinquency_x_branch_relative"] = (
        obs["group_delinquency_rate"].fillna(0) * obs["branch_relative_payment_ratio"].fillna(0)
    )
    obs["rm_dpd_x_branch_relative"] = (
        obs["rm_portfolio_dpd_rate"].fillna(0) * obs["branch_relative_payment_ratio"].fillna(0)
    )
    obs["streak_x_group_delinquency"] = (
        obs["positive_pay_streak"].fillna(0) * obs["group_delinquency_rate"].fillna(0)
    )
    obs["branch_overdue_x_rm_recovery"] = (
        obs["branch_overdue_rate"].fillna(0) * obs["rm_recovery_rate"].fillna(0)
    )

    # -------------------------------------------------------------------------
    # v0.17.0: Phase 1 new features
    # -------------------------------------------------------------------------

    # P1.1: Within-group distributional features
    # Captures dispersion within the JLG group — "weakest link" pattern
    obs["group_payment_ratio_std"]  = obs.groupby("group_id")["payment_ratio"].transform("std").fillna(0)
    obs["group_payment_ratio_min"]  = obs.groupby("group_id")["payment_ratio"].transform("min").fillna(1)
    obs["group_peer_rank"] = obs.groupby("group_id")["payment_ratio"].rank(pct=True, ascending=True)
    obs["group_peer_rank"] = obs["group_peer_rank"].fillna(0.5)

    # P1.4: Second-degree contagion (same branch, different group)
    # Branch-wide delinquency excluding this account's own group contribution
    total_per_branch   = obs.groupby("branch")["account_no"].transform("count")
    overdue_per_branch = obs.groupby("branch")["no_payment_flag"].transform("sum")
    overdue_per_group  = obs.groupby("group_id")["no_payment_flag"].transform("sum")
    size_per_group     = obs.groupby("group_id")["account_no"].transform("count")
    branch_ex_group_n  = (total_per_branch - size_per_group).clip(lower=1)
    branch_ex_group_ov = (overdue_per_branch - overdue_per_group).clip(lower=0)
    obs["branch_nongroup_delinquency_rate"] = (
        branch_ex_group_ov / branch_ex_group_n
    ).fillna(0)

    # P1.5: Time-weighted 6-month payment ratio
    # Exponential weighting: current month carries most weight
    pr0 = obs["payment_ratio"].fillna(1)
    pr1 = obs["payment_ratio_lag1"].fillna(1)
    pr2 = obs["payment_ratio_lag2"].fillna(1)
    pr3 = obs["payment_ratio_lag3"].fillna(1)
    pr4 = obs["payment_ratio_lag4"].fillna(1)
    pr5 = obs["payment_ratio_lag5"].fillna(1)
    obs["payment_ratio_6m"] = (
        0.35 * pr0 + 0.25 * pr1 + 0.15 * pr2 + 0.10 * pr3 + 0.08 * pr4 + 0.07 * pr5
    )

    # P1.7: Second derivative of group delinquency (acceleration of deterioration)
    obs["group_delinquency_rate_delta2"] = (
        obs["group_delinquency_rate_delta"].fillna(0)
        - (obs["group_delinquency_rate_lag1"].fillna(0) - obs["group_delinquency_rate_lag2"].fillna(0))
    )

    # P1.7b: Payment volatility over 3 months — std of last 3 payment ratios
    pr_3m = pd.DataFrame({"t0": pr0, "t1": pr1, "t2": pr2})
    obs["payment_volatility_3m"] = pr_3m.std(axis=1).fillna(0)

    # P1.7c: Simplified CUSUM: current payment_ratio vs 6-month weighted mean
    obs["payment_ratio_vs_6m"] = obs["payment_ratio"].fillna(1) - obs["payment_ratio_6m"]

    # P1.2: Excess payment flag — account paid more than demanded (strong health signal)
    # Uses partial_payment_flag (0=full pay, 1=partial, 2=no pay) to derive excess
    # Deposit status "Excess Paid" is captured as no_payment_flag=0 + partial_payment_flag=0
    # Best proxy from available features: no_payment_flag=0 AND payment_ratio > 1.0 (pre-cap)
    # Use pos_dpd == 0 as corroborating signal that POS system shows zero overdue
    obs["excess_payment_proxy"] = (
        (obs["no_payment_flag"].fillna(1) == 0) &
        (obs["consecutive_nonpay"].fillna(1) == 0) &
        (obs["pos_bucket"].fillna(1) == 0)
    ).astype(float)

    return obs


# ---------------------------------------------------------------------------
# Public API
# ---------------------------------------------------------------------------

def build_pair(
    month_t: str,
    month_t1: str,
    current_only: bool = True,
    _cache: dict[str, pd.DataFrame] | None = None,
) -> pd.DataFrame:
    """
    Build a labelled dataset for one T -> T+1 pair.

    Parameters
    ----------
    month_t      : observation month (features come from here)
    month_t1     : label month (deposit_status outcome comes from here)
    current_only : if True, restrict obs to dpd=0 accounts (pure EW)
    _cache       : optional shared DataFrame cache (passed by build_training_panel)
    """
    print(f"\n  [PAIR] {month_t} -> {month_t1}")
    eng_t  = _load_and_engineer(month_t,  _cache)
    eng_t1 = _load_and_engineer(month_t1, _cache)

    if current_only:
        dpd_t = pd.to_numeric(eng_t["dpd"], errors="coerce")
        obs = eng_t[dpd_t == 0].copy()
        print(f"    Current (dpd=0) accounts at {month_t}: {len(obs):,}")
    else:
        obs = eng_t.copy()

    # Attach T-1 / T-2 payment lag features before labelling
    obs = attach_all_lag_features(obs, month_t, _cache)

    labelled = build_label_ew(obs, eng_t1)
    labelled["obs_month"] = month_t
    return labelled


def build_training_panel(
    pairs: Sequence[tuple[str, str]],
    current_only: bool = True,
) -> pd.DataFrame:
    """
    Stack multiple T -> T+1 pairs into one training DataFrame.
    Uses a shared cache so each demand file is read from disk at most once.
    """
    cache: dict[str, pd.DataFrame] = {}
    chunks = []
    for t, t1 in pairs:
        chunk = build_pair(t, t1, current_only=current_only, _cache=cache)
        chunks.append(chunk)

    panel = pd.concat(chunks, ignore_index=True)
    pos_rate = panel[EW_LABEL_COL].mean()
    print(
        f"\n  [PANEL] Total: {len(panel):,} rows | "
        f"positive rate: {panel[EW_LABEL_COL].sum():,} ({pos_rate:.2%}) | "
        f"months: {panel['obs_month'].nunique()}"
    )
    return panel
