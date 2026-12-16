"""LogicGateLayer (Layer 4B)"""

from __future__ import annotations

import numpy as np
import pandas as pd

from score002.pipeline import LayerBase


_BOCPD_FLAG      = "bocpd_flag"
_CONTAGION_FLAG  = "contagion_flag"
_IF_FLAG         = "if_outlier_flag"
_PEER_FLAG       = "peer_outlier_flag"
_CROSS_FLAG      = "cross_diverger_flag"
_SILENT_FLAG     = "silent_firsttimer_flag"
_EW_BAND         = "ew_band"
_PIPELINE_BAND   = "pipeline_band"


def _reason_code(row: pd.Series) -> str:
    codes = []
    if row.get(_BOCPD_FLAG,     0) == 1: codes.append("regime_changer")
    if row.get(_CONTAGION_FLAG, 0) == 1: codes.append("contagion_victim")
    if row.get(_IF_FLAG,        0) == 1: codes.append("structural_cliff")
    if row.get(_PEER_FLAG,      0) == 1: codes.append("peer_outlier")
    if row.get(_EW_BAND,      "")  == "High Risk": codes.append("ew_high")
    return ",".join(codes) if codes else "none"


def _action_type(row: pd.Series, n_signals: int) -> str:
    if row.get(_EW_BAND, "") == "High Risk":
        return "model_high_risk"
    if n_signals >= 3:
        return "immediate_call"
    if n_signals == 2:
        if row.get(_BOCPD_FLAG, 0) == 1 and row.get(_IF_FLAG, 0) == 1:
            return "immediate_call"
        return "priority_visit"
    if n_signals == 1:
        return "field_monitoring"
    return "standard"


class LogicGateLayer(LayerBase):
    """Layer 4B: Compound-signal logic gate."""

    name = "Logic Gate (Layer 4B)"

    def fit(self, train_df: pd.DataFrame, label_col: str) -> None:
        pass

    def score(self, df: pd.DataFrame) -> pd.DataFrame:
        """Vectorised: computes signal_count, reason_code, action_type for each account."""
        n = len(df)

        bocpd    = (df[_BOCPD_FLAG].fillna(0)     == 1).values if _BOCPD_FLAG     in df.columns else np.zeros(n, bool)
        contag   = (df[_CONTAGION_FLAG].fillna(0) == 1).values if _CONTAGION_FLAG in df.columns else np.zeros(n, bool)
        if_flag  = (df[_IF_FLAG].fillna(0)        == 1).values if _IF_FLAG        in df.columns else np.zeros(n, bool)
        peer     = (df[_PEER_FLAG].fillna(0)      == 1).values if _PEER_FLAG      in df.columns else np.zeros(n, bool)
        cross    = (df[_CROSS_FLAG].fillna(0)     == 1).values if _CROSS_FLAG     in df.columns else np.zeros(n, bool)
        silent   = (df[_SILENT_FLAG].fillna(0)    == 1).values if _SILENT_FLAG    in df.columns else np.zeros(n, bool)
        ew_high  = (df[_EW_BAND].fillna("")       == "High Risk").values if _EW_BAND in df.columns else np.zeros(n, bool)

        sig_count = (bocpd.astype(int) + contag.astype(int) + if_flag.astype(int)
                     + peer.astype(int) + cross.astype(int) + silent.astype(int))

        def _rc(b, c, i, p, x, s, e):
            parts = []
            if b: parts.append("regime_changer")
            if c: parts.append("contagion_victim")
            if i: parts.append("structural_cliff")
            if p: parts.append("peer_outlier")
            if x: parts.append("cross_diverger")
            if s: parts.append("silent_first_timer")
            if e: parts.append("ew_high")
            return ",".join(parts) if parts else "none"

        reason_codes = [_rc(bocpd[k], contag[k], if_flag[k], peer[k], cross[k], silent[k], ew_high[k])
                        for k in range(n)]

        def _at(k):
            if ew_high[k]:
                return "model_high_risk"
            sc = int(sig_count[k])
            if sc >= 3:
                return "immediate_call"
            if sc == 2:
                if (bocpd[k] and if_flag[k]) or (cross[k] and contag[k]):
                    return "immediate_call"
                return "priority_visit"
            if sc == 1:
                return "field_monitoring"
            return "standard"

        action_types = [_at(k) for k in range(n)]

        return pd.DataFrame({
            "signal_count": sig_count,
            "reason_code":  reason_codes,
            "action_type":  action_types,
        }, index=df.index)

    def band_decision(self, score_df: pd.DataFrame) -> pd.Series:
        """Promote Medium Risk to High Risk for accounts with >=2 archetype signals."""
        if "signal_count" not in score_df.columns:
            raise ValueError("Call score() before band_decision()")

        if _PIPELINE_BAND in score_df.columns:
            band = score_df[_PIPELINE_BAND].copy()
        elif _EW_BAND in score_df.columns:
            band = score_df[_EW_BAND].copy()
        else:
            band = pd.Series("Low Risk", index=score_df.index)

        med_mask       = band == "Medium Risk"
        multi_signal   = score_df["signal_count"] >= 2
        promote_mask   = med_mask & multi_signal
        band[promote_mask] = "High Risk"

        return band

    def archetype_mask(self, score_df: pd.DataFrame) -> pd.Series:
        """Mark accounts promoted by the logic gate (compound signal)."""
        if "signal_count" not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        if _PIPELINE_BAND not in score_df.columns:
            return pd.Series(False, index=score_df.index)
        med_mask     = score_df[_PIPELINE_BAND] == "Medium Risk"
        multi_signal = score_df["signal_count"] >= 2
        return med_mask & multi_signal
