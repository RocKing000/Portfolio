"""Early Warning label construction."""

from __future__ import annotations

import warnings
import pandas as pd

PAID_STATUSES    = {"1 EMI", "Excess Paid"}
PARTIAL_STATUSES = {"Short Paid"}
KNOWN_STATUSES   = PAID_STATUSES | PARTIAL_STATUSES


def _validate_deposit_status_vocab(status_series: pd.Series, month_label: str = "") -> None:
    """Warn if deposit_status contains unexpected values (silent label drift guard)."""
    known_with_nan = KNOWN_STATUSES | {"nan", ""}
    vals = status_series.astype(str).str.strip().str.lower().unique()
    unknown = [v for v in vals if v not in {s.lower() for s in known_with_nan} and v != "nan"]
    if unknown:
        import warnings
        warnings.warn(
            f"[LABEL] {month_label} deposit_status has UNEXPECTED values (may be mislabelled as not-paid): "
            f"{unknown[:10]}"
        )


def _outcome_category(status: pd.Series) -> pd.Series:
    """Breaks the next-month deposit_status down into what actually produced it:"""
    blank = status.isna()
    s = status.astype(str).str.strip()
    blank = blank | s.str.lower().isin({"nan", ""})
    cat = pd.Series("other_unexpected", index=status.index, dtype=object)
    cat[s.isin(PAID_STATUSES)] = "paid"
    cat[s.isin(PARTIAL_STATUSES)] = "explicit_short_paid"
    cat[blank] = "blank_missing"
    return cat


def build_label_ew(
    obs_df: pd.DataFrame,
    next_df: pd.DataFrame,
    account_col: str = "account_no",
    deposit_col: str = "deposit_status",
    label_col: str = "label_ew_not_paid",
    category_col: str = "label_outcome_category",
) -> pd.DataFrame:
    """Build early-warning label by joining obs_df (month T) with next_df (month T+1)."""
    if account_col not in obs_df.columns:
        raise KeyError(f"build_label_ew: '{account_col}' not in obs_df")
    if deposit_col not in next_df.columns:
        raise KeyError(
            f"build_label_ew: '{deposit_col}' not in next_df. "
            f"Available: {list(next_df.columns[:10])}"
        )

    next_ids = set(next_df[account_col].astype(str).str.strip())

    next_pay = (
        next_df[[account_col, deposit_col]]
        .copy()
        .assign(**{account_col: lambda d: d[account_col].astype(str).str.strip()})
        .drop_duplicates(subset=[account_col], keep="last")
    )

    obs_copy = obs_df.copy()
    obs_copy[account_col] = obs_copy[account_col].astype(str).str.strip()

    merged = obs_copy.merge(
        next_pay.rename(columns={deposit_col: "_next_deposit"}),
        on=account_col, how="left",
    )

    not_found = ~merged[account_col].isin(next_ids)
    n_unknown = not_found.sum()
    if n_unknown > 0:
        warnings.warn(
            f"build_label_ew: {n_unknown:,} accounts not found in next month's file - excluded."
        )
    merged = merged[~not_found].copy()

    _validate_deposit_status_vocab(merged["_next_deposit"], month_label=deposit_col)

    next_status = merged["_next_deposit"].astype(str).str.strip()
    merged[label_col] = (~next_status.isin(PAID_STATUSES)).astype(int)
    merged[category_col] = _outcome_category(merged["_next_deposit"])
    merged = merged.drop(columns=["_next_deposit"])

    pos_rate = merged[label_col].mean()
    n_pos    = merged[label_col].sum()
    cat_counts = merged.loc[merged[label_col] == 1, category_col].value_counts()
    print(
        f"  [LABEL] {len(merged):,} accounts labelled | "
        f"positive (not paid next month): {n_pos:,} ({pos_rate:.2%})"
    )
    if n_pos > 0:
        print(f"  [LABEL] positive breakdown: {cat_counts.to_dict()}")
    return merged
