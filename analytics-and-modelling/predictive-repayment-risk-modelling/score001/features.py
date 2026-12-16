"""Feature engineering pipeline."""

from __future__ import annotations

import numpy as np
import pandas as pd

from .config import BUCKET_ORD, COLUMN_MAP, CANONICAL_COLS, MODEL_FEATURES
from .validation import validate_dataframe, SafeModeError

GROUP_DPD_CAP = 360


def normalize_columns(df: pd.DataFrame) -> pd.DataFrame:
    """Apply COLUMN_MAP to rename raw columns to canonical names."""
    df = df.copy()
    df = df.loc[:, ~df.columns.duplicated(keep="first")]
    df.rename(columns=COLUMN_MAP, inplace=True)
    df = df.loc[:, ~df.columns.duplicated(keep="first")]
    df["account_no"] = df["account_no"].astype(str).str.strip()
    return df


def stack_months(frames: list[pd.DataFrame], max_missing_dpd: float = 0.05) -> pd.DataFrame:
    """Stack monthly demand files (each already carrying snapshot_month) into one panel."""
    out = []
    for df in frames:
        n = normalize_columns(df)
        month = n["snapshot_month"].iloc[0]
        missing = pd.to_numeric(n["dpd"], errors="coerce").isna().mean() if "dpd" in n.columns else 1.0
        if missing > max_missing_dpd:
            raise ValueError(f"dpd missing for {missing:.1%} of rows in {month:%Y-%m}; check the column header")
        out.append(n)
    return pd.concat(out, ignore_index=True)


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
    """Compute all derived features on a single-month snapshot."""
    df = df.copy()

    df["dpd"] = pd.to_numeric(df["dpd"], errors="coerce")

    coll = df["collection_amount"].fillna(0)
    df["payment_ratio"] = np.where(df["demand"] > 0, coll / df["demand"], np.nan)
    df["payment_ratio"] = df["payment_ratio"].clip(0, 1.0)

    def _bucket_to_ord(b):
        if pd.isna(b):
            return np.nan
        return BUCKET_ORD.get(str(b).strip(), np.nan)

    df["bucket_ord"] = df["bucket"].apply(_bucket_to_ord)
    df["bucket_ord_missing"] = df["bucket_ord"].isna().astype(int)

    df["disb_date"] = pd.to_datetime(df["disb_date"], errors="coerce")
    df["loan_age_days"] = (obs_date - df["disb_date"]).dt.days
    df["loan_age_days_missing"] = df["loan_age_days"].isna().astype(int)

    df["npa_flag_binary"] = (
        df["npa_flag"].astype(str).str.strip().str.upper() == "Y"
    ).astype(int)

    df["partial_payment_flag"] = (
        df["deposit_status"].astype(str).str.strip() == "Short Paid"
    ).astype(int)

    raw_status = df["deposit_status"].astype(str).str.strip().str.lower()
    df["no_payment_flag"] = (
        df["deposit_status"].isna()
        | raw_status.isin({"nan", "", "n/a", "not paid", "no payment"})
    ).astype(int)

    if "emi_end_date" in df.columns:
        df["emi_end_date"] = pd.to_datetime(df["emi_end_date"], errors="coerce")
        df["remaining_tenure_days"] = (df["emi_end_date"] - obs_date).dt.days
    else:
        df["remaining_tenure_days"] = np.nan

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

    if "neft_fail" in df.columns:
        neft_raw = df["neft_fail"].astype(str).str.strip().str.upper()
        df["neft_fail_flag"] = (neft_raw == "Y").astype(int)
    else:
        df["neft_fail_flag"] = 0

    df["payment_status"] = np.where(
        df["no_payment_flag"] == 1, 2,
        np.where(df["partial_payment_flag"] == 1, 1, 0)
    )

    if "external_bucket" in df.columns:
        df["external_bucket_ord"] = df["external_bucket"].map(BUCKET_ORD).fillna(np.nan)
    else:
        df["external_bucket_ord"] = np.nan

    return df


def add_group_features(df: pd.DataFrame) -> pd.DataFrame:
    """lending group-level aggregates. Computed from capped DPD to prevent"""
    df = df.copy()
    dpd_capped = df["dpd"].clip(upper=GROUP_DPD_CAP).fillna(0)
    df["_dpd_for_group"] = dpd_capped

    grp = df.groupby("group_id").agg(
        group_max_dpd=("_dpd_for_group", "max"),
        group_size=("account_no", "count"),
        _group_sum_delinquent=("_dpd_for_group", lambda x: (x > 0).sum()),
    ).reset_index()
    grp["group_any_b2plus"] = (grp["group_max_dpd"] >= 31).astype(int)
    grp["group_max_dpd_missing"] = 0

    grp["group_delinquency_rate_missing"] = (grp["group_size"] == 1).astype(int)

    df = df.merge(grp, on="group_id", how="left")

    own_delinquent = (df["_dpd_for_group"] > 0).astype(int)
    peers_delinquent = df["_group_sum_delinquent"] - own_delinquent
    peers_count = (df["group_size"] - 1).clip(lower=1)
    df["group_delinquency_rate"] = np.where(
        df["group_size"] <= 1,
        np.nan,
        (peers_delinquent / peers_count).round(4),
    )
    df.drop(columns=["_group_sum_delinquent"], inplace=True)

    no_group = df["group_id"].isna()
    df.loc[no_group, "group_max_dpd_missing"] = 1
    df.loc[no_group, "group_delinquency_rate_missing"] = 1

    df.drop(columns=["_dpd_for_group"], inplace=True)

    df["log_group_max_dpd"]        = np.log1p(df["group_max_dpd"].fillna(0))
    df["log_group_delinquency_rate"] = np.log1p(df["group_delinquency_rate"].fillna(0))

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
    """Extract the model input matrix (MODEL_FEATURES columns only, or the given list,"""
    from .config import MODEL_FEATURES
    matrix = pd.DataFrame(index=df.index)
    for feat in (features or MODEL_FEATURES):
        if feat in df.columns:
            matrix[feat] = df[feat]
        elif feat.endswith("_missing"):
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
    """Full feature engineering pipeline for one monthly snapshot."""
    df = normalize_columns(df)
    df = add_missing_canonical_cols(df)
    df = cast_numeric_columns(df)

    df = filter_valid_demand_rows(df)

    if validate:
        validate_dataframe(df, snap_month=snap_month, block_on_critical=block_on_critical)

    df.drop_duplicates(subset=["account_no"], keep="last", inplace=True)

    df = add_derived_features(df, obs_date)
    df = add_group_features(df)
    df = add_branch_features(df)
    df = add_rm_features(df)

    from score001.customer_features import attach_customer_features
    df = attach_customer_features(df)

    return df
