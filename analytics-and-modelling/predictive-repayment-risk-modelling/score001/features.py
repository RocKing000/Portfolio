"""
Feature engineering pipeline.

Fixes vs original scripts:
1. arrear_amnt excluded from model features (available only Jun 2026+).
2. DPD kept as raw numeric (fixes R3 metric-structure violation from USGE audit)
   AND as bucket ordinal (keeps categorical signal). Both enter the model.
3. group_delinquency_rate added (proportion of group with dpd>0, not just max).
4. group_max_dpd outlier-capped before propagating to all members.
5. loan_age_days_missing indicator added (fixes silent NaN propagation).
6. npa_flag_binary added (binary version of NPA FLAG).
7. Group aggregates use capped DPD — corrupted records don't contaminate all members.
"""

from __future__ import annotations

import numpy as np
import pandas as pd

from .config import BUCKET_ORD, COLUMN_MAP, CANONICAL_COLS, MODEL_FEATURES
from .validation import validate_dataframe, SafeModeError

# Maximum DPD allowed in group aggregates (outlier cap)
# 360 = 12 missed EMIs; beyond this is a data entry error or NPA reclassification artifact
GROUP_DPD_CAP = 360


def normalize_columns(df: pd.DataFrame) -> pd.DataFrame:
    """Apply COLUMN_MAP to rename raw columns to canonical names."""
    df = df.copy()
    # Drop duplicate column names (keep first) before renaming
    # Some Excel exports produce duplicate headers (e.g., two 'State' columns)
    df = df.loc[:, ~df.columns.duplicated(keep="first")]
    df.rename(columns=COLUMN_MAP, inplace=True)
    # After rename, deduplicate again (two source cols mapping to same canonical name)
    df = df.loc[:, ~df.columns.duplicated(keep="first")]
    df["account_no"] = df["account_no"].astype(str).str.strip()
    return df


def add_missing_canonical_cols(df: pd.DataFrame) -> pd.DataFrame:
    """Add NaN for any canonical column not present in the file."""
    for c in CANONICAL_COLS:
        if c not in df.columns:
            df[c] = np.nan
    return df[CANONICAL_COLS].copy()


def cast_numeric_columns(df: pd.DataFrame) -> pd.DataFrame:
    """Coerce numeric columns to float, leaving non-convertible values as NaN."""
    df = df.copy()
    numeric_cols = ["dpd", "balance", "sanction_limit", "demand", "collection_amount",
                    "arrear_amnt", "int_rate", "period_months"]
    for col in numeric_cols:
        if col in df.columns:
            df[col] = pd.to_numeric(df[col], errors="coerce")
    # Balance is stored as negative in the source ledger (liability convention).
    # abs() here so all downstream ratio features compute in the correct direction.
    if "balance" in df.columns:
        df["balance"] = df["balance"].abs()
    return df


def filter_valid_demand_rows(df: pd.DataFrame) -> pd.DataFrame:
    """Drop rows where demand is null or <= 0. These are not scoreable accounts."""
    return df[df["demand"].notna() & (df["demand"] > 0)].copy()


def _safe_dpd(df: pd.DataFrame) -> pd.Series:
    """Return DPD as numeric, with cap applied. NaN preserved (not silently set to 0)."""
    dpd = pd.to_numeric(df["dpd"], errors="coerce")
    dpd_capped = dpd.clip(upper=GROUP_DPD_CAP)
    return dpd_capped


def add_derived_features(df: pd.DataFrame, obs_date: pd.Timestamp) -> pd.DataFrame:
    """
    Compute all derived features on a single-month snapshot.

    Parameters
    ----------
    df       : Normalized, demand-filtered dataframe for one snapshot month.
    obs_date : End-of-month date for loan_age_days calculation (e.g., 2026-01-31).

    Returns
    -------
    df with additional feature columns.
    """
    df = df.copy()

    # 1. DPD — keep raw numeric (NOT filled to 0 here; NaN means unknown)
    df["dpd"] = pd.to_numeric(df["dpd"], errors="coerce")

    # 2. payment_ratio — capped at 1.0; values >1 are excess payments, not informative for EW
    coll = df["collection_amount"].fillna(0)
    df["payment_ratio"] = np.where(df["demand"] > 0, coll / df["demand"], np.nan)
    df["payment_ratio"] = df["payment_ratio"].clip(0, 1.0)

    # 3. bucket_ord + missingness indicator
    def _bucket_to_ord(b):
        if pd.isna(b):
            return np.nan
        return BUCKET_ORD.get(str(b).strip(), np.nan)

    df["bucket_ord"] = df["bucket"].apply(_bucket_to_ord)
    df["bucket_ord_missing"] = df["bucket_ord"].isna().astype(int)

    # 4. loan_age_days + missingness indicator
    df["disb_date"] = pd.to_datetime(df["disb_date"], errors="coerce")
    df["loan_age_days"] = (obs_date - df["disb_date"]).dt.days
    df["loan_age_days_missing"] = df["loan_age_days"].isna().astype(int)

    # 5. npa_flag_binary
    df["npa_flag_binary"] = (
        df["npa_flag"].astype(str).str.strip().str.upper() == "Y"
    ).astype(int)

    # 6. partial_payment_flag — "Short Paid" this month = leading EW signal
    df["partial_payment_flag"] = (
        df["deposit_status"].astype(str).str.strip() == "Short Paid"
    ).astype(int)

    # 7. no_payment_flag — NaN or explicit non-payment deposit_status = missed this cycle
    raw_status = df["deposit_status"].astype(str).str.strip().str.lower()
    df["no_payment_flag"] = (
        df["deposit_status"].isna()
        | raw_status.isin({"nan", "", "n/a", "not paid", "no payment"})
    ).astype(int)

    # 8. remaining_tenure_days — days from obs_date to EMI end date (negative = overdue)
    if "emi_end_date" in df.columns:
        df["emi_end_date"] = pd.to_datetime(df["emi_end_date"], errors="coerce")
        df["remaining_tenure_days"] = (df["emi_end_date"] - obs_date).dt.days
    else:
        df["remaining_tenure_days"] = np.nan

    # 9. Lifecycle coordinate features (v0.10.0)
    #    balance_utilization: fraction of sanctioned amount still outstanding (0=repaid, 1=new)
    #    lifecycle_stage: normalised arc position loan_age/period (0=start, 1=end)
    #    terminal_stage_flag: last ~15% of arc — near-maturity fatigue zone
    #    lifecycle_adjusted_payment: payment_ratio weighted by arc position
    #    NaN lifecycle_stage for months where period_months is absent (Nov/Dec-25); tree handles NaN.
    sanction = df["sanction_limit"] if "sanction_limit" in df.columns else pd.Series(np.nan, index=df.index)
    df["balance_utilization"] = np.where(
        sanction > 0,
        (df["balance"] / sanction).clip(0, 1),
        np.nan,
    )
    loan_age_months = df["loan_age_days"] / 30.44
    period = pd.to_numeric(df.get("period_months"), errors="coerce") if "period_months" in df.columns else pd.Series(np.nan, index=df.index)
    df["lifecycle_stage"] = np.where(
        period > 0,
        (loan_age_months / period).clip(0, 1.2),
        np.nan,
    )
    df["terminal_stage_flag"] = (
        df["lifecycle_stage"].notna() & (df["lifecycle_stage"] > 0.85)
    ).astype(int)
    df["lifecycle_adjusted_payment"] = (
        df["payment_ratio"] * df["lifecycle_stage"].fillna(0.5)
    )

    # 10. neft_fail_flag — failed auto-debit; raw value is "Y" for fail, "-" for clean
    if "neft_fail" in df.columns:
        neft_raw = df["neft_fail"].astype(str).str.strip().str.upper()
        df["neft_fail_flag"] = (neft_raw == "Y").astype(int)
    else:
        df["neft_fail_flag"] = 0

    # 11. payment_status — 3-class: 0=paid, 1=short paid, 2=no payment
    #     Consolidates sparse partial_payment_flag signal with no_payment_flag
    df["payment_status"] = np.where(
        df["no_payment_flag"] == 1, 2,
        np.where(df["partial_payment_flag"] == 1, 1, 0)
    )

    # 12. bank_bucket_ord — bank's own DPD bucket (independent second view)
    if "bank_bucket" in df.columns:
        df["bank_bucket_ord"] = df["bank_bucket"].map(BUCKET_ORD).fillna(np.nan)
    else:
        df["bank_bucket_ord"] = np.nan

    return df


def add_group_features(df: pd.DataFrame) -> pd.DataFrame:
    """
    JLG group-level aggregates. Computed from capped DPD to prevent
    group-wide contamination from a single corrupted record.

    Key fix: group_delinquency_rate (proportion with dpd>0) added.
    Original only had group_max_dpd and group_any_b2plus.
    """
    df = df.copy()
    dpd_capped = df["dpd"].clip(upper=GROUP_DPD_CAP).fillna(0)
    df["_dpd_for_group"] = dpd_capped

    grp = df.groupby("group_id").agg(
        group_max_dpd=("_dpd_for_group", "max"),
        group_size=("account_no", "count"),
        _group_sum_delinquent=("_dpd_for_group", lambda x: (x > 0).sum()),
    ).reset_index()
    grp["group_any_b2plus"] = (grp["group_max_dpd"] >= 31).astype(int)
    grp["group_max_dpd_missing"] = 0  # group agg is always computed

    # Mark groups with only 1 member (singleton) — aggregates are unstable
    grp["group_delinquency_rate_missing"] = (grp["group_size"] == 1).astype(int)

    df = df.merge(grp, on="group_id", how="left")

    # Corrected group_delinquency_rate: exclude the scored account's own DPD contribution.
    # For dpd=0 accounts (EW population), own contribution is always 0, so numerator is
    # just group_sum_delinquent. Denominator shrinks by 1 to exclude self.
    # For singletons (group_size=1), rate is undefined — set to NaN (handled via missing flag).
    own_delinquent = (df["_dpd_for_group"] > 0).astype(int)
    peers_delinquent = df["_group_sum_delinquent"] - own_delinquent
    peers_count = (df["group_size"] - 1).clip(lower=1)  # avoid /0 for singletons
    df["group_delinquency_rate"] = np.where(
        df["group_size"] <= 1,
        np.nan,
        (peers_delinquent / peers_count).round(4),
    )
    df.drop(columns=["_group_sum_delinquent"], inplace=True)

    # If group_id is null, all group features are NaN → flag as missing
    no_group = df["group_id"].isna()
    df.loc[no_group, "group_max_dpd_missing"] = 1
    df.loc[no_group, "group_delinquency_rate_missing"] = 1

    df.drop(columns=["_dpd_for_group"], inplace=True)

    # Log transforms — reduces extreme right-skew (skew 3.0→1.67 for group_max_dpd)
    df["log_group_max_dpd"]        = np.log1p(df["group_max_dpd"].fillna(0))
    df["log_group_delinquency_rate"] = np.log1p(df["group_delinquency_rate"].fillna(0))

    # v0.10.0: Group lifecycle dispersion — std of remaining_tenure_days within group.
    # High dispersion = members at heterogeneous lifecycle stages = weaker mutual guarantee.
    # Uses remaining_tenure_days (from emi_end_date, present in all months).
    if "remaining_tenure_days" in df.columns:
        rtd = pd.to_numeric(df["remaining_tenure_days"], errors="coerce")
        grp_disp = df.copy()
        grp_disp["_rtd"] = rtd
        disp = grp_disp.groupby("group_id")["_rtd"].std().reset_index()
        disp.columns = ["group_id", "group_lifecycle_dispersion"]
        df = df.merge(disp, on="group_id", how="left")
    else:
        df["group_lifecycle_dispersion"] = np.nan

    return df


def add_branch_features(df: pd.DataFrame) -> pd.DataFrame:
    """Branch-level delinquency and NPA aggregates."""
    df = df.copy()
    dpd_capped = df["dpd"].clip(upper=GROUP_DPD_CAP).fillna(0)
    df["_dpd_br"] = dpd_capped
    npa_y = (df["npa_flag"].astype(str).str.strip().str.upper() == "Y").astype(int)
    df["_npa_br"] = npa_y

    br = df.groupby("branch").agg(
        branch_overdue_rate=("_dpd_br", lambda x: round((x > 0).mean(), 4)),
        branch_npa_rate=("_npa_br", "mean"),
    ).reset_index()

    df = df.merge(br, on="branch", how="left")

    no_branch = df["branch"].isna()
    df["branch_overdue_rate_missing"] = no_branch.astype(int)
    df.loc[~no_branch, "branch_overdue_rate_missing"] = df.loc[~no_branch, "branch_overdue_rate"].isna().astype(int)

    df.drop(columns=["_dpd_br", "_npa_br"], inplace=True)
    return df


def add_rm_features(df: pd.DataFrame) -> pd.DataFrame:
    """Relationship manager portfolio quality aggregates."""
    df = df.copy()
    pay_ratio = df["payment_ratio"].clip(0, 2)
    dpd_capped = df["dpd"].clip(upper=GROUP_DPD_CAP).fillna(0)
    df["_pay_rm"] = pay_ratio
    df["_dpd_rm"] = dpd_capped

    rm = df.groupby("rm_name").agg(
        rm_recovery_rate=("_pay_rm", lambda x: round((x >= 0.9).mean(), 4)),
        rm_portfolio_dpd_rate=("_dpd_rm", lambda x: round((x > 0).mean(), 4)),
    ).reset_index()

    df = df.merge(rm, on="rm_name", how="left")

    no_rm = df["rm_name"].isna()
    df["rm_recovery_rate_missing"] = no_rm.astype(int)
    df.loc[~no_rm, "rm_recovery_rate_missing"] = df.loc[~no_rm, "rm_recovery_rate"].isna().astype(int)

    df.drop(columns=["_pay_rm", "_dpd_rm"], inplace=True)
    return df


def build_feature_matrix(df: pd.DataFrame, features: list[str] | None = None) -> pd.DataFrame:
    """
    Extract the model input matrix (MODEL_FEATURES columns only, or the given list,
    so a saved model can be scored with the inputs it was trained on).
    Missing indicator columns are filled with 0 (they're binary flags).
    Other NaN values are LEFT as NaN — HistGradientBoostingClassifier handles them.
    """
    from .config import MODEL_FEATURES
    matrix = pd.DataFrame(index=df.index)
    for feat in (features or MODEL_FEATURES):
        if feat in df.columns:
            matrix[feat] = df[feat]
        elif feat.endswith("_missing"):
            # Missing indicator: default 0 (not missing) if not computed
            matrix[feat] = 0
        else:
            matrix[feat] = np.nan
    return matrix


def run_feature_engineering(
    df: pd.DataFrame,
    obs_date: pd.Timestamp,
    snap_month: str = "",
    validate: bool = True,
    block_on_critical: bool = True,
) -> pd.DataFrame:
    """
    Full feature engineering pipeline for one monthly snapshot.

    Parameters
    ----------
    df               : Raw dataframe (unnormalized).
    obs_date         : Observation date (for loan_age_days).
    snap_month       : "YYYY-MM" string (for validation).
    validate         : Run schema validation before processing.
    block_on_critical: Raise SafeModeError on critical validation failures.

    Returns
    -------
    Dataframe with all features and MODEL_FEATURES columns present.
    """
    # Step 1: normalize
    df = normalize_columns(df)
    df = add_missing_canonical_cols(df)
    df = cast_numeric_columns(df)

    # Step 2: filter
    df = filter_valid_demand_rows(df)

    # Step 3: validate (after normalization, before feature computation)
    if validate:
        validate_dataframe(df, snap_month=snap_month, block_on_critical=block_on_critical)

    # Step 4: dedup (keep last)
    df.drop_duplicates(subset=["account_no"], keep="last", inplace=True)

    # Step 5: features
    df = add_derived_features(df, obs_date)
    df = add_group_features(df)
    df = add_branch_features(df)
    df = add_rm_features(df)

    # Step 6: customer demographics (left-join; NaN for unmatched — HGBC handles natively)
    from score001.customer_features import attach_customer_features  # noqa: PLC0415
    df = attach_customer_features(df)

    return df
