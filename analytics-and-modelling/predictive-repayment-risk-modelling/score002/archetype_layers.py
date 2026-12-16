"""Phase 5 archetype layers."""

from __future__ import annotations

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase

_EXT_BUCKET_ORD  = "external_bucket_ord"
_EXT_BUCKET_STR  = "external_bucket"
_INT_BUCKET_ORD   = "bucket_ord"
_NEFT_FAIL_FLAG   = "neft_fail_flag"
_DEPOSIT_STATUS   = "deposit_status"

_EXT_BUCKET_ORD_MAP = {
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

_CD_EXT_MIN      = 1
_CD_SCORE_THRESH  = 0.30

_LOAN_AGE_COL     = "loan_age_days"
_GROUP_DELQ_COL   = "group_delinquency_rate"
_BOCPD_FLAG_COL   = "bocpd_flag"

_SF_MAX_AGE       = 90
_SF_GROUP_DELQ    = 0.08


def _resolve_ext_ord(df: pd.DataFrame) -> tuple[np.ndarray, bool]:
    """Resolve external system bucket ordinal from either the numeric column (external_bucket_ord)"""
    if _EXT_BUCKET_ORD in df.columns and df[_EXT_BUCKET_ORD].notna().any():
        return df[_EXT_BUCKET_ORD].fillna(-1).values, True

    if _EXT_BUCKET_STR in df.columns and df[_EXT_BUCKET_STR].notna().any():
        raw = df[_EXT_BUCKET_STR].fillna("").str.strip().str.lower()
        ord_arr = raw.map(lambda s: _EXT_BUCKET_ORD_MAP.get(s, -1)).values.astype(float)
        return ord_arr, True

    return np.full(len(df), -1, dtype=float), False


def _compute_diverger_score(df: pd.DataFrame) -> tuple[pd.Series, np.ndarray]:
    """Composite divergence score.  Only signal 1 (external_bucket_ord) is truly"""
    n = len(df)
    score = np.zeros(n)
    signals_fired = np.zeros(n, dtype=int)

    ext_ord, has_ext = _resolve_ext_ord(df)
    if has_ext:
        contrib = np.clip(ext_ord / 3.0, 0, 1)
        score += 2.0 * contrib
        signals_fired += (ext_ord >= _CD_EXT_MIN).astype(int)

    if _NEFT_FAIL_FLAG in df.columns:
        neft = df[_NEFT_FAIL_FLAG].fillna(0).values.clip(0, 1)
        score += 0.5 * neft
        signals_fired += (neft >= 0.5).astype(int)

    max_score = 2.5
    return pd.Series(score / max_score, index=df.index), signals_fired


class CrossSystemDivergerLayer(LayerBase):
    """Layer 5A: Cross-System Diverger - external system vs internal classification mismatch."""

    name = "Cross-System Diverger (Layer 5A)"

    def __init__(self, score_thresh: float = _CD_SCORE_THRESH):
        self.score_thresh = score_thresh

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        cs, signals_fired = _compute_diverger_score(df)

        ext_ord, has_ext = _resolve_ext_ord(df)
        if not has_ext:
            return pd.DataFrame({
                "cross_diverger_score": cs.values,
                "cross_diverger_flag":  np.full(len(df), -1, dtype=int),
            }, index=df.index)

        bank_missing = (ext_ord < 0)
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
        low_mask = band == "Low Risk"
        band[low_mask & (score_df["cross_diverger_flag"] == 1)] = "Medium Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "cross_diverger_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["cross_diverger_flag"] == 1


class SilentFirstTimerLayer(LayerBase):
    """Layer 5B: Silent First-Timer - new loan, no BOCPD history, stressed group."""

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

        if _LOAN_AGE_COL in df.columns:
            new_loan = df[_LOAN_AGE_COL].fillna(9999).values <= self.max_loan_age
        else:
            new_loan = np.zeros(n, bool)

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
