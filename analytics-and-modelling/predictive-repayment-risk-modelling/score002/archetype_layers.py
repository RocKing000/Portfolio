"""
SCORE002 — Phase 5 archetype layers.

CrossSystemDivergerLayer (5A) — "Cross-System Diverger"
  Accounts where the bank's external bucket classification contradicts the
  internal demand/collection system at the scoring month.
  bank_bucket_ord >= 1 (bank says overdue) while the account is internally B0
  is a signal the v0.18.0 EW model never saw (bank_bucket_ord is NOT in its
  57 features).  Routes to Medium Risk so the Logic Gate can combine it with
  the contagion_flag signal for compound promotion.

  Note: bank_bucket_ord is all-NaN in the current dataset (panel never computes
  it).  The layer derives the ordinal from the raw bank_bucket string column
  using _BANK_BUCKET_ORD_MAP as a fallback.

SilentFirstTimerLayer (5B) — "Silent First-Timer"
  New loans (loan_age_days <= 90) sitting inside a stressed group
  (group_delinquency_rate >= 8%).  The EW model zero-imputes missing lag
  features for these accounts, making its score unreliable for early detection.
  Routes directly to High Risk — the combination of new loan + group stress is
  a strong specific risk indicator independent of BOCPD history.

  Note: bocpd_flag == -1 never fires in practice because the panel zero-imputes
  missing lags, so BOCPD always has >= 3 apparent observations.  The layer
  uses loan_age_days + group_delinquency_rate directly instead.

Output columns:
  cross_diverger_score   float  0–1 (bank bucket divergence magnitude)
  cross_diverger_flag    int    1 = diverger, 0 = not, -1 = bank data missing
  silent_firsttimer_flag int    1 = silent first-timer, 0 = not
"""

from __future__ import annotations

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase

# ---------------------------------------------------------------------------
# CrossSystemDivergerLayer constants
# ---------------------------------------------------------------------------
_BANK_BUCKET_ORD  = "bank_bucket_ord"   # numeric — all NaN in current dataset (not computed by panel)
_BANK_BUCKET_STR  = "bank_bucket"       # raw string column — always present; used as fallback
_INT_BUCKET_ORD   = "bucket_ord"        # always 0 in B0 EW population
_NEFT_FAIL_FLAG   = "neft_fail_flag"    # supplementary: in EW features, low weight
_DEPOSIT_STATUS   = "deposit_status"    # raw; label is derived from NEXT month's version

# Mapping from bank_bucket string → ordinal severity (0=current, 1=B1, 2=B2, 3=B3+, 4=NPA)
_BANK_BUCKET_ORD_MAP = {
    "regular":   0,
    "x1":        1,
    "b1":        1,
    "x2":        2,
    "b2":        2,
    "x3":        3,
    "b3":        3,
    "npa":       4,
    "written off": 4,
}

_CD_BANK_MIN      = 1      # bank_bucket_ord >= 1 → bank says not current
_CD_SCORE_THRESH  = 0.30   # composite divergence score threshold for flag=1

# ---------------------------------------------------------------------------
# SilentFirstTimerLayer constants
# ---------------------------------------------------------------------------
_LOAN_AGE_COL     = "loan_age_days"
_GROUP_DELQ_COL   = "group_delinquency_rate"
_BOCPD_FLAG_COL   = "bocpd_flag"

_SF_MAX_AGE       = 90     # new loan: <= 90 days since disbursement
_SF_GROUP_DELQ    = 0.08   # group must have ≥ 8% delinquency rate


# ---------------------------------------------------------------------------
# CrossSystemDivergerLayer
# ---------------------------------------------------------------------------

def _resolve_bank_ord(df: pd.DataFrame) -> tuple[np.ndarray, bool]:
    """
    Resolve bank bucket ordinal from either the numeric column (bank_bucket_ord)
    or the raw string column (bank_bucket).  Returns (bank_ord_array, has_bank).
    bank_bucket_ord is all NaN in the current dataset — the panel never computed it,
    so we derive it from the raw string column when the numeric one is missing/all-NaN.
    """
    if _BANK_BUCKET_ORD in df.columns and df[_BANK_BUCKET_ORD].notna().any():
        return df[_BANK_BUCKET_ORD].fillna(-1).values, True

    if _BANK_BUCKET_STR in df.columns and df[_BANK_BUCKET_STR].notna().any():
        raw = df[_BANK_BUCKET_STR].fillna("").str.strip().str.lower()
        ord_arr = raw.map(lambda s: _BANK_BUCKET_ORD_MAP.get(s, -1)).values.astype(float)
        return ord_arr, True

    return np.full(len(df), -1, dtype=float), False


def _compute_diverger_score(df: pd.DataFrame) -> tuple[pd.Series, np.ndarray]:
    """
    Composite divergence score.  Only signal 1 (bank_bucket_ord) is truly
    novel to v0.18.0 — neft_fail_flag is an EW feature but the combination
    adds precision when both fire.
    """
    n = len(df)
    score = np.zeros(n)
    signals_fired = np.zeros(n, dtype=int)

    # Signal 1: bank classification worse than internal (main signal)
    # Accept numeric bank_bucket_ord or derive from raw bank_bucket string.
    bank_ord, has_bank = _resolve_bank_ord(df)
    if has_bank:
        # Normalise: bank_bucket_ord 1→B1, 2→B2, 3→B3+/NPA cap at 3
        contrib = np.clip(bank_ord / 3.0, 0, 1)
        score += 2.0 * contrib                     # weight 2.0 — primary signal
        signals_fired += (bank_ord >= _CD_BANK_MIN).astype(int)

    # Signal 2: neft_fail_flag (already in EW features, small weight)
    if _NEFT_FAIL_FLAG in df.columns:
        neft = df[_NEFT_FAIL_FLAG].fillna(0).values.clip(0, 1)
        score += 0.5 * neft
        signals_fired += (neft >= 0.5).astype(int)

    max_score = 2.5
    return pd.Series(score / max_score, index=df.index), signals_fired


class CrossSystemDivergerLayer(LayerBase):
    """
    Layer 5A: Cross-System Diverger — bank vs internal classification mismatch.
    Routes to Medium Risk so the Logic Gate can combine it with contagion_flag.
    """

    name = "Cross-System Diverger (Layer 5A)"

    def __init__(self, score_thresh: float = _CD_SCORE_THRESH):
        self.score_thresh = score_thresh

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        cs, signals_fired = _compute_diverger_score(df)

        bank_ord, has_bank = _resolve_bank_ord(df)
        if not has_bank:
            return pd.DataFrame({
                "cross_diverger_score": cs.values,
                "cross_diverger_flag":  np.full(len(df), -1, dtype=int),
            }, index=df.index)

        bank_missing = (bank_ord < 0)
        flags = np.where(
            (~bank_missing) & (cs >= self.score_thresh) & (signals_fired >= 1),
            1, 0
        ).astype(int)
        flags[bank_missing] = -1

        return pd.DataFrame({
            "cross_diverger_score": cs.values,
            "cross_diverger_flag":  flags,
        }, index=df.index)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        if "cross_diverger_flag" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")
        if "pipeline_band" in score_df.columns:
            band = score_df["pipeline_band"].copy()
        elif "ew_band" in score_df.columns:
            band = score_df["ew_band"].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)
        # Route divergers from Low Risk → Medium Risk only (don't override existing HR)
        low_mask = band == "Low Risk"
        band[low_mask & (score_df["cross_diverger_flag"] == 1)] = "Medium Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "cross_diverger_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["cross_diverger_flag"] == 1


# ---------------------------------------------------------------------------
# SilentFirstTimerLayer
# ---------------------------------------------------------------------------

class SilentFirstTimerLayer(LayerBase):
    """
    Layer 5B: Silent First-Timer — new loan, no BOCPD history, stressed group.
    Routes directly to High Risk: the EW model's score is unreliable for these
    accounts because lag features are imputed from population medians.
    """

    name = "Silent First-Timer (Layer 5B)"

    def __init__(self,
                 max_loan_age: int  = _SF_MAX_AGE,
                 min_group_delq: float = _SF_GROUP_DELQ):
        self.max_loan_age   = max_loan_age
        self.min_group_delq = min_group_delq

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        n = len(df)

        # Condition 1: new loan (short tenure)
        if _LOAN_AGE_COL in df.columns:
            new_loan = df[_LOAN_AGE_COL].fillna(9999).values <= self.max_loan_age
        else:
            new_loan = np.zeros(n, bool)

        # Condition 2: group is stressed
        # bocpd_flag == -1 was the original proxy for "no payment history" but never fires
        # because the panel zero-imputes missing lags.  loan_age_days alone is the reliable
        # proxy: if the loan is <= 90 days old, the EW model's lag features are imputed noise.
        if _GROUP_DELQ_COL in df.columns:
            group_stressed = df[_GROUP_DELQ_COL].fillna(0).values >= self.min_group_delq
        else:
            group_stressed = np.zeros(n, bool)

        flags = np.where(new_loan & group_stressed, 1, 0).astype(int)

        return pd.DataFrame({
            "silent_firsttimer_flag": flags,
        }, index=df.index)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        if "silent_firsttimer_flag" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")
        if "pipeline_band" in score_df.columns:
            band = score_df["pipeline_band"].copy()
        elif "ew_band" in score_df.columns:
            band = score_df["ew_band"].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)
        band[score_df["silent_firsttimer_flag"] == 1] = "High Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "silent_firsttimer_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["silent_firsttimer_flag"] == 1
