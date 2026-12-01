"""
SCORE002 — BOCPDLayer (Layer 2A)
Bayesian Online Change Point Detection on the no_payment_flag time series.
Targets the "Regime Changer" defaulter archetype:
  accounts that had a stable paying history but underwent a distributional
  regime shift in the last 1-3 months.

Algorithm: Adams & MacKay (2007) BOCPD with Bernoulli-Beta conjugate pair.
Series:  [lag5, lag4, lag3, lag2, lag1, current]  (oldest → newest, 6 points)
Output columns:
  bocpd_cp_score   float  Posterior probability mass on run-lengths <= 2
  bocpd_flag       int    1 = regime change detected, 0 = none, -1 = insufficient history
  bocpd_cp_month   int    Estimated months ago of the most likely change point (0 = this month)
"""

from __future__ import annotations

from typing import Optional

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase

# Ordered oldest → newest
_LAG_COLS = [
    "no_payment_flag_lag5",
    "no_payment_flag_lag4",
    "no_payment_flag_lag3",
    "no_payment_flag_lag2",
    "no_payment_flag_lag1",
    "no_payment_flag",
]
_MIN_LEN        = 3      # minimum valid observations
_HAZARD         = 1 / 6  # prior expected run length = 6 months
_ALPHA0         = 0.5    # Beta prior (Jeffreys)
_BETA0          = 0.5
_CP_THRESH      = 0.45   # bocpd_cp_score threshold for bocpd_flag=1
_RECENT_MONTHS  = 2      # cp_month <= this → "active" Regime Changer archetype


# ---------------------------------------------------------------------------
# Core BOCPD (single series)
# ---------------------------------------------------------------------------

def _bocpd_bernoulli(series: np.ndarray,
                     hazard: float = _HAZARD,
                     alpha0: float = _ALPHA0,
                     beta0:  float = _BETA0) -> tuple[float, int]:
    """
    BOCPD for a Bernoulli series (0/1).
    Returns (cp_score, cp_month) where:
      cp_score  = P(run_length_T <= 2)  — probability of a recent change point
      cp_month  = most likely run length at T  (0 = change happened this month)
    """
    series = np.asarray(series, dtype=float)
    # Drop leading NaNs, keep trailing valid values
    valid = ~np.isnan(series)
    series = series[valid]
    T = len(series)

    if T < _MIN_LEN:
        return -1.0, -1

    # R[k] = unnormalised P(r_t = k, x_{1:t}) — only current time step kept
    R = np.zeros(T + 1)
    R[0] = 1.0
    alpha = np.full(T + 1, alpha0)
    beta  = np.full(T + 1, beta0)

    for t in range(T):
        x = series[t]
        # Predictive: P(x_t | run starting k steps ago)
        p_obs = alpha[:t + 1] / (alpha[:t + 1] + beta[:t + 1])
        if x == 0:
            p_obs = 1.0 - p_obs
        p_obs = np.clip(p_obs, 1e-10, 1.0 - 1e-10)

        # Changepoint mass (run resets to 0)
        cp_mass = np.sum(R[:t + 1] * p_obs * hazard)

        # Growth mass (run length increments)
        R_new = np.zeros(T + 1)
        R_new[1:t + 2] = R[:t + 1] * p_obs * (1.0 - hazard)
        R_new[0] = cp_mass

        # Update sufficient statistics
        alpha_new = np.zeros(T + 1)
        beta_new  = np.zeros(T + 1)
        alpha_new[1:t + 2] = alpha[:t + 1] + x
        beta_new[1:t + 2]  = beta[:t + 1]  + (1.0 - x)
        alpha_new[0] = alpha0
        beta_new[0]  = beta0

        R     = R_new
        alpha = alpha_new
        beta  = beta_new

    # Posterior over run lengths at time T
    R_sum = R.sum()
    if R_sum < 1e-15:
        return 0.0, T
    R /= R_sum

    # cp_score: mass on run lengths 0, 1, 2 (change point in last 3 months)
    cp_score  = float(R[:_RECENT_MONTHS + 1].sum())
    # Most likely run length (0 = change this month, T = no change in series)
    cp_month  = int(np.argmax(R[:T + 1]))

    return cp_score, cp_month


# ---------------------------------------------------------------------------
# Vectorised over a DataFrame
# ---------------------------------------------------------------------------

def _score_dataframe(df: pd.DataFrame) -> pd.DataFrame:
    """Run BOCPD on all accounts in df. Returns columns:
       bocpd_cp_score, bocpd_flag, bocpd_cp_month, active_archetype (partial)
    """
    avail_lags = [c for c in _LAG_COLS if c in df.columns]
    n = len(df)
    cp_scores  = np.zeros(n)
    cp_months  = np.full(n, -1, dtype=int)
    flags      = np.full(n, -1, dtype=int)  # default: insufficient history

    if len(avail_lags) < _MIN_LEN:
        return pd.DataFrame({
            "bocpd_cp_score": cp_scores,
            "bocpd_flag":     flags,
            "bocpd_cp_month": cp_months,
        }, index=df.index)

    series_mat = df[avail_lags].values.astype(float)  # (n, T)

    for i in range(n):
        row = series_mat[i]
        score, month = _bocpd_bernoulli(row)
        cp_scores[i] = score
        cp_months[i] = month
        if score < 0:          # insufficient history
            flags[i] = -1
        elif score >= _CP_THRESH:
            flags[i] = 1
        else:
            flags[i] = 0

    return pd.DataFrame({
        "bocpd_cp_score": cp_scores,
        "bocpd_flag":     flags,
        "bocpd_cp_month": cp_months,
    }, index=df.index)


# ---------------------------------------------------------------------------
# BOCPDLayer
# ---------------------------------------------------------------------------

class BOCPDLayer(LayerBase):
    """
    Layer 2A: BOCPD-based Regime Changer detector.
    Operates on accounts passed to it (FN residual from EWLayer in eval mode,
    or Medium + Low Risk accounts in inference mode).
    Upgrades accounts with bocpd_flag=1 to High Risk.
    Does not downgrade any account.
    """

    name = "BOCPD Temporal (Layer 2A)"

    def __init__(self, cp_thresh: float = _CP_THRESH,
                 recent_months: int = _RECENT_MONTHS):
        self.cp_thresh     = cp_thresh
        self.recent_months = recent_months

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        # BOCPD is parameter-free (no training required).
        # Threshold could be tuned here on val set in future.
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        return _score_dataframe(df)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        """
        Upgrade to High Risk if bocpd_flag=1.
        Preserve existing pipeline_band for all other accounts.
        """
        if "bocpd_flag" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")

        # Start from existing pipeline band if available, else default
        if "pipeline_band" in score_df.columns:
            band = score_df["pipeline_band"].copy()
        elif "ew_band" in score_df.columns:
            band = score_df["ew_band"].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)

        # Upgrade: bocpd_flag=1 → High Risk (never downgrade)
        upgrade_mask = score_df["bocpd_flag"] == 1
        band[upgrade_mask] = "High Risk"

        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        """
        Returns a boolean Series: True = active Regime Changer archetype.
        Condition: bocpd_flag=1 AND cp_month <= recent_months.
        """
        if "bocpd_flag" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        flag   = score_df["bocpd_flag"] == 1
        recent = score_df["bocpd_cp_month"].between(0, self.recent_months)
        return flag & recent
