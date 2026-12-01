"""
Early Warning label construction.

label_ew_not_paid = 1 if account had dpd=0 at month T
                      AND deposit_status at month T+1 is NOT in PAID_STATUSES.

This matches the actual_not_paid ground truth in the evaluation pipeline:
  PAID_STATUSES = {"1 EMI", "Excess Paid"}
  NaN deposit_status = no collection recorded = NOT PAID = label 1
  "Short Paid" = partial payment = NOT PAID = label 1

Accounts that disappear by T+1 (loan closed, paid off) are excluded.
"""

from __future__ import annotations

import warnings
import pandas as pd

PAID_STATUSES    = {"1 EMI", "Excess Paid"}
PARTIAL_STATUSES = {"Short Paid"}
# Any value outside these three groups = unexpected → warning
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


def build_label_ew(
    obs_df: pd.DataFrame,
    next_df: pd.DataFrame,
    account_col: str = "account_no",
    deposit_col: str = "deposit_status",
    label_col: str = "label_ew_not_paid",
) -> pd.DataFrame:
    """
    Build early-warning label by joining obs_df (month T) with next_df (month T+1).

    Label = 1 if account's deposit_status at T+1 is NOT in {"1 EMI", "Excess Paid"}
    (i.e., missed payment or partial payment).

    Parameters
    ----------
    obs_df  : month T accounts filtered to dpd=0 (current)
    next_df : month T+1 accounts (full file)

    Returns
    -------
    obs_df with `label_col` added. Rows not found in next_df are dropped.
    """
    if account_col not in obs_df.columns:
        raise KeyError(f"build_label_ew: '{account_col}' not in obs_df")
    if deposit_col not in next_df.columns:
        raise KeyError(
            f"build_label_ew: '{deposit_col}' not in next_df. "
            f"Available: {list(next_df.columns[:10])}"
        )

    # Use a sentinel join: track which accounts are actually present in next_df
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

    # Accounts not found in next_df at all → unknown outcome → drop
    not_found = ~merged[account_col].isin(next_ids)
    n_unknown = not_found.sum()
    if n_unknown > 0:
        warnings.warn(
            f"build_label_ew: {n_unknown:,} accounts not found in next month's file — excluded."
        )
    merged = merged[~not_found].copy()

    # Validate deposit_status vocabulary before labelling (guards against silent drift)
    _validate_deposit_status_vocab(merged["_next_deposit"], month_label=deposit_col)

    # label = 1 if deposit_status at T+1 NOT IN PAID_STATUSES
    # NaN deposit_status = no collection = NOT PAID = 1
    next_status = merged["_next_deposit"].astype(str).str.strip()
    merged[label_col] = (~next_status.isin(PAID_STATUSES)).astype(int)
    merged = merged.drop(columns=["_next_deposit"])

    pos_rate = merged[label_col].mean()
    n_pos    = merged[label_col].sum()
    print(
        f"  [LABEL] {len(merged):,} accounts labelled | "
        f"positive (not paid next month): {n_pos:,} ({pos_rate:.2%})"
    )
    return merged
