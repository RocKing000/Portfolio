"""
SCORE002 — ContagionLayer (Layer 3A) + PeerOutlierLayer (Layer 3B)
Phase 3: Graph / social contagion archetypes.

ContagionLayer   — "Contagion Victim"
  Accounts that are individually current but sit inside a group or branch
  that is actively deteriorating this month.  The EW model already carries
  contagion signals as features, but the non-linear combination that catches
  FN accounts tends to be: (group just spiked) AND (account itself still paying).

PeerOutlierLayer — "Peer Outlier"
  Accounts that are significantly worse than their within-group peers across
  multiple payment dimensions simultaneously.  The EW model regularises these
  per-feature signals; they can still separate defaulters in the FN residual
  when applied as conjunctive thresholds.

Output columns:
  contagion_score    float  0–1 composite group-stress score
  contagion_flag     int    1 = Contagion Victim flagged, 0 = not, -1 = insufficient data
  peer_stress_score  float  0–1 composite peer-deviation score
  peer_outlier_flag  int    1 = Peer Outlier flagged, 0 = not, -1 = insufficient data
"""

from __future__ import annotations

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase

# ---------------------------------------------------------------------------
# ContagionLayer constants
# ---------------------------------------------------------------------------
_C_DELTA_COL       = "group_delinquency_rate_delta"
_C_B2PLUS_COL      = "group_any_b2plus"
_C_RATE_COL        = "group_delinquency_rate"
_C_ACCEL_COL       = "group_delinquency_rate_delta2"
_C_BRANCH_COL      = "branch_overdue_rate_delta"
_C_BRANCH_RATE_COL = "branch_nongroup_delinquency_rate"

# Thresholds
_C_DELTA_THRESH  = 0.08   # group default rate jumped ≥8pp this month
_C_RATE_THRESH   = 0.20   # ≥20% of group is in arrears
_C_ACCEL_THRESH  = 0.04   # second derivative > 4pp acceleration
_C_BRANCH_THRESH = 0.03   # branch also deteriorating
_C_SCORE_THRESH  = 0.65   # composite threshold for flag=1 (requires 2+ strong signals)
_C_MIN_SIGNALS   = 2      # minimum number of individual signals that must fire

# ---------------------------------------------------------------------------
# PeerOutlierLayer constants
# ---------------------------------------------------------------------------
_P_RANK_COL      = "group_peer_rank"        # 0=worst, 1=best in group
_P_PAY_DEV_COL   = "payment_ratio_deviation"  # account - group mean
_P_NOPAY_DEV_COL = "no_payment_deviation"     # account no_pay - group mean
_P_VOLATILITY    = "payment_volatility_3m"    # high volatility = erratic

# Thresholds
_P_RANK_THRESH   = 0.15   # bottom 15% within group
_P_PAY_THRESH    = -0.15  # 15pp below group payment mean
_P_NOPAY_THRESH  =  0.15  # 15pp more likely to miss than group
_P_SCORE_THRESH  = 0.45   # composite threshold for flag=1


# ---------------------------------------------------------------------------
# ContagionLayer
# ---------------------------------------------------------------------------

def _compute_contagion_score(df: pd.DataFrame) -> tuple[pd.Series, np.ndarray]:
    """
    Composite contagion score (0–1) from group / branch deterioration signals.
    Returns (score_series, signals_fired_count_array).
    Missing columns default to 0 (safe fallback).
    """
    n = len(df)
    score = np.zeros(n)
    # Track how many individual signal thresholds fire for each account
    signals_fired = np.zeros(n, dtype=int)

    # Signal 1: group default rate spiked this month (strongest signal)
    if _C_DELTA_COL in df.columns:
        delta = df[_C_DELTA_COL].fillna(0).values
        contrib = 1.5 * np.clip(delta / _C_DELTA_THRESH, 0, 1)
        score += contrib
        signals_fired += (delta >= _C_DELTA_THRESH).astype(int)

    # Signal 2: group has a severely delinquent member (B2+)
    if _C_B2PLUS_COL in df.columns:
        b2 = df[_C_B2PLUS_COL].fillna(0).values.clip(0, 1)
        score += 1.0 * b2
        signals_fired += (b2 >= 0.5).astype(int)

    # Signal 3: overall group default rate is high
    if _C_RATE_COL in df.columns:
        rate = df[_C_RATE_COL].fillna(0).values
        score += 1.0 * np.clip(rate / _C_RATE_THRESH, 0, 1)
        signals_fired += (rate >= _C_RATE_THRESH).astype(int)

    # Signal 4: group is accelerating (second derivative)
    if _C_ACCEL_COL in df.columns:
        accel = df[_C_ACCEL_COL].fillna(0).values
        score += 0.5 * np.clip(accel / _C_ACCEL_THRESH, 0, 1)
        signals_fired += (accel >= _C_ACCEL_THRESH).astype(int)

    # Signal 5: branch is also deteriorating (macro contagion)
    if _C_BRANCH_COL in df.columns:
        bdelta = df[_C_BRANCH_COL].fillna(0).values
        score += 0.5 * np.clip(bdelta / _C_BRANCH_THRESH, 0, 1)
        signals_fired += (bdelta >= _C_BRANCH_THRESH).astype(int)

    # Normalise to [0, 1]
    max_score = 4.5
    return pd.Series(score / max_score, index=df.index), signals_fired


class ContagionLayer(LayerBase):
    """
    Layer 3A: Contagion Victim detector.
    Accounts in groups/branches under active deterioration this month.
    Only flags accounts that are currently paying themselves — looking for
    the forward-looking contagion effect before the individual miss occurs.
    """

    name = "Contagion (Layer 3A)"

    def __init__(self, score_thresh: float = _C_SCORE_THRESH):
        self.score_thresh = score_thresh

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass  # rule-based, no training needed

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        cs, signals_fired = _compute_contagion_score(df)

        # Flag = 1 only if:
        #   1. composite score ≥ threshold (multiple strong signals required at 0.65)
        #   2. at least _C_MIN_SIGNALS individual signal thresholds fired
        #   3. account is itself currently paying (forward-looking contagion)
        currently_paying = pd.Series(True, index=df.index)
        if "no_payment_flag" in df.columns:
            currently_paying = df["no_payment_flag"].fillna(1) < 0.5

        flags = np.where(
            (cs >= self.score_thresh)
            & (signals_fired >= _C_MIN_SIGNALS)
            & currently_paying,
            1, 0
        ).astype(int)

        # -1 for accounts with no useful group signals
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
        # Route to Medium Risk (not High Risk): group-level signals are too broad for
        # High Risk escalation — the signal marks accounts for Phase 4 logic gate review.
        # Medium Risk accounts pass through to PeerOutlierLayer.
        low_mask = band == "Low Risk"
        band[low_mask & (score_df["contagion_flag"] == 1)] = "Medium Risk"
        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        if "contagion_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        return score_df["contagion_flag"] == 1


# ---------------------------------------------------------------------------
# PeerOutlierLayer
# ---------------------------------------------------------------------------

def _compute_peer_stress_score(df: pd.DataFrame) -> pd.Series:
    """
    Composite peer-outlier score (0–1) from within-group deviation signals.
    """
    n = len(df)
    score = np.zeros(n)

    # Signal 1: bottom-ranked within group (strongest within-group signal)
    if _P_RANK_COL in df.columns:
        rank = df[_P_RANK_COL].fillna(0.5).values
        # rank=0 → worst → score=1; rank=1 → best → score=0
        score += 1.5 * np.clip((_P_RANK_THRESH - rank) / _P_RANK_THRESH, 0, 1)

    # Signal 2: payment ratio much below group mean
    if _P_PAY_DEV_COL in df.columns:
        dev = df[_P_PAY_DEV_COL].fillna(0).values
        # dev is negative when below group — more negative → higher score
        score += 1.5 * np.clip((-dev) / abs(_P_PAY_THRESH), 0, 1)

    # Signal 3: no-payment flag much above group mean
    if _P_NOPAY_DEV_COL in df.columns:
        ndev = df[_P_NOPAY_DEV_COL].fillna(0).values
        score += 1.0 * np.clip(ndev / _P_NOPAY_THRESH, 0, 1)

    # Signal 4: high payment volatility (erratic — neither consistently bad nor good)
    if _P_VOLATILITY in df.columns:
        vol = df[_P_VOLATILITY].fillna(0).values
        score += 0.5 * np.clip(vol / 0.25, 0, 1)

    max_score = 4.5
    return pd.Series(score / max_score, index=df.index)


class PeerOutlierLayer(LayerBase):
    """
    Layer 3B: Peer Outlier detector.
    Accounts significantly worse than their within-group peers across
    payment ratio, no-payment deviation, and within-group rank.
    """

    name = "Peer Outlier (Layer 3B)"

    def __init__(self, score_thresh: float = _P_SCORE_THRESH):
        self.score_thresh = score_thresh

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        ps = _compute_peer_stress_score(df)

        flags = np.where(ps >= self.score_thresh, 1, 0).astype(int)

        # -1 for accounts with no useful peer signals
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
