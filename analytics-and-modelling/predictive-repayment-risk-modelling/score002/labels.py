"""
Early Warning label construction.

label_ew_not_paid = 1 if account had dpd=0 at month T
                      AND deposit_status at month T+1 is NOT in PAID_STATUSES.

This matches the actual_not_paid ground truth in the evaluation pipeline:
  PAID_STATUSES = {"1 EMI", "Excess Paid"}
  NaN deposit_status = no collection recorded = NOT PAID = label 1
  "Short Paid" = partial payment = NOT PAID = label 1

Accounts that disappear by T+1 (loan closed, paid off) are excluded.

label_outcome_category breaks the binary label down into what actually drove it:
"paid", "explicit_short_paid", "blank_missing", or "other_unexpected" (vocabulary
drift). This exists because the overwhelming majority of label_ew_not_paid=1 rows
come from a blank/missing status, not an explicit non-paid status, and the two are
not necessarily the same phenomenon. See
outputs/evaluation/supplementary_audits/LABEL_QUALITY_NOTE.md for the real numbers
and what they do and do not establish. label_ew_not_paid itself is unchanged, kept
for backward compatibility with everything that already reads it.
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


def _outcome_category(status: pd.Series) -> pd.Series:
    """
    Breaks the next-month deposit_status down into what actually produced it:
    "paid", "explicit_short_paid", "blank_missing", or "other_unexpected".

    Checks for blank/missing on the original (pre-stringified) values via isna():
    `.astype(str)` does not reliably turn NaN into the literal string "nan" once a
    column already has mixed types (object dtype), so a pure string-pattern check
    can silently miss real NaNs. isin() against a fixed status set correctly treats
    an unconverted NaN as "not paid" either way, which is why the original binary
    label was never affected by this, only this category breakdown would have been.
    """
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
    """
    Build early-warning label by joining obs_df (month T) with next_df (month T+1).

    Label = 1 if account's deposit_status at T+1 is NOT in {"1 EMI", "Excess Paid"}
    (i.e., missed payment or partial payment).

    Also adds `category_col`, a 3+1-way breakdown of what actually drove the label:
    "paid", "explicit_short_paid", "blank_missing", or "other_unexpected". This does
    not change label_ew_not_paid's value, it only explains it. See the module
    docstring for why this split exists.

    Parameters
    ----------
    obs_df  : month T accounts filtered to dpd=0 (current)
    next_df : month T+1 accounts (full file)

    Returns
    -------
    obs_df with `label_col` and `category_col` added. Rows not found in next_df
    are dropped.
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
