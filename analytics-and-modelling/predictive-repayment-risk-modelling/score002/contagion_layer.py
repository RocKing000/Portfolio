"""ContagionLayer (Layer 3A) + PeerOutlierLayer (Layer 3B)"""

from __future__ import annotations

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase

_C_DELTA_COL       = "group_delinquency_rate_delta"
_C_B2PLUS_COL      = "group_any_b2plus"
_C_RATE_COL        = "group_delinquency_rate"
_C_ACCEL_COL       = "group_delinquency_rate_delta2"
_C_BRANCH_COL      = "branch_overdue_rate_delta"
_C_BRANCH_RATE_COL = "branch_nongroup_delinquency_rate"

_C_DELTA_THRESH  = 0.08
_C_RATE_THRESH   = 0.20
_C_ACCEL_THRESH  = 0.04
_C_BRANCH_THRESH = 0.03
_C_SCORE_THRESH  = 0.65
_C_MIN_SIGNALS   = 2

_P_RANK_COL      = "group_peer_rank"
_P_PAY_DEV_COL   = "payment_ratio_deviation"
_P_NOPAY_DEV_COL = "no_payment_deviation"
_P_VOLATILITY    = "payment_volatility_3m"

_P_RANK_THRESH   = 0.15
_P_PAY_THRESH    = -0.15
_P_NOPAY_THRESH  =  0.15
_P_SCORE_THRESH  = 0.45


def _compute_contagion_score(df: pd.DataFrame) -> tuple[pd.Series, np.ndarray]:
    """Composite contagion score (0-1) from group / branch deterioration signals."""
    n = len(df)
    score = np.zeros(n)
    signals_fired = np.zeros(n, dtype=int)

    if _C_DELTA_COL in df.columns:
        delta = df[_C_DELTA_COL].fillna(0).values
        contrib = 1.5 * np.clip(delta / _C_DELTA_THRESH, 0, 1)
        score += contrib
        signals_fired += (delta >= _C_DELTA_THRESH).astype(int)

    if _C_B2PLUS_COL in df.columns:
        b2 = df[_C_B2PLUS_COL].fillna(0).values.clip(0, 1)
        score += 1.0 * b2
        signals_fired += (b2 >= 0.5).astype(int)

    if _C_RATE_COL in df.columns:
        rate = df[_C_RATE_COL].fillna(0).values
        score += 1.0 * np.clip(rate / _C_RATE_THRESH, 0, 1)
        signals_fired += (rate >= _C_RATE_THRESH).astype(int)

    if _C_ACCEL_COL in df.columns:
        accel = df[_C_ACCEL_COL].fillna(0).values
        score += 0.5 * np.clip(accel / _C_ACCEL_THRESH, 0, 1)
        signals_fired += (accel >= _C_ACCEL_THRESH).astype(int)

    if _C_BRANCH_COL in df.columns:
        bdelta = df[_C_BRANCH_COL].fillna(0).values
        score += 0.5 * np.clip(bdelta / _C_BRANCH_THRESH, 0, 1)
        signals_fired += (bdelta >= _C_BRANCH_THRESH).astype(int)

    max_score = 4.5
    return pd.Series(score / max_score, index=df.index), signals_fired


class ContagionLayer(LayerBase):
    """Layer 3A: Contagion Victim detector."""

    name = "Contagion (Layer 3A)"

    def __init__(self, score_thresh: float = _C_SCORE_THRESH):
        self.score_thresh = score_thresh

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        cs, signals_fired = _compute_contagion_score(df)

        currently_paying = pd.Series(True, index=df.index)
        if "no_payment_flag" in df.columns:
            currently_paying = df["no_payment_flag"].fillna(1) < 0.5

        flags = np.where(
            (cs >= self.score_thresh)
            & (signals_fired >= _C_MIN_SIGNALS)
            & currently_paying,
            1, 0
        ).astype(int)

        has_signal = any(c in df.columns for c in [_C_DELTA_COL, _C_B2PLUS_COL, _C_RATE_COL])
        if not has_signal:
            flags[:] = -1

        return pd.DataFrame({
            "contagion_score": cs.values,
            "contagion_flag":  flags,
        }, index=df.index)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        if "contagion_flag" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")
        if "pipeline_band" in score_df.columns:
            band = score_df["pipeline_band"].copy()
        elif "ew_band" in score_df.columns:
            band = score_df["ew_band"].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)
        low_mask = band == "Low Risk"
        band[low_mask & (score_df["contagion_flag"] == 1)] = "Medium Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "contagion_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["contagion_flag"] == 1


def _compute_peer_stress_score(df: pd.DataFrame) -> pd.Series:
    """Composite peer-outlier score (0-1) from within-group deviation signals."""
    n = len(df)
    score = np.zeros(n)

    if _P_RANK_COL in df.columns:
        rank = df[_P_RANK_COL].fillna(0.5).values
        score += 1.5 * np.clip((_P_RANK_THRESH - rank) / _P_RANK_THRESH, 0, 1)

    if _P_PAY_DEV_COL in df.columns:
        dev = df[_P_PAY_DEV_COL].fillna(0).values
        score += 1.5 * np.clip((-dev) / abs(_P_PAY_THRESH), 0, 1)

    if _P_NOPAY_DEV_COL in df.columns:
        ndev = df[_P_NOPAY_DEV_COL].fillna(0).values
        score += 1.0 * np.clip(ndev / _P_NOPAY_THRESH, 0, 1)

    if _P_VOLATILITY in df.columns:
        vol = df[_P_VOLATILITY].fillna(0).values
        score += 0.5 * np.clip(vol / 0.25, 0, 1)

    max_score = 4.5
    return pd.Series(score / max_score, index=df.index)


class PeerOutlierLayer(LayerBase):
    """Layer 3B: Peer Outlier detector."""

    name = "Peer Outlier (Layer 3B)"

    def __init__(self, score_thresh: float = _P_SCORE_THRESH):
        self.score_thresh = score_thresh

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        ps = _compute_peer_stress_score(df)

        flags = np.where(ps >= self.score_thresh, 1, 0).astype(int)

        has_signal = any(c in df.columns for c in [_P_RANK_COL, _P_PAY_DEV_COL, _P_NOPAY_DEV_COL])
        if not has_signal:
            flags[:] = -1

        return pd.DataFrame({
            "peer_stress_score": ps.values,
            "peer_outlier_flag": flags,
        }, index=df.index)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        if "peer_outlier_flag" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")
        if "pipeline_band" in score_df.columns:
            band = score_df["pipeline_band"].copy()
        elif "ew_band" in score_df.columns:
            band = score_df["ew_band"].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)
        band[score_df["peer_outlier_flag"] == 1] = "High Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "peer_outlier_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["peer_outlier_flag"] == 1
