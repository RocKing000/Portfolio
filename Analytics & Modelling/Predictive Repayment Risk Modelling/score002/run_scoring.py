"""
SCORE002 Early Warning — live scoring run.

Tiers:
  T1 Critical   Stage-1 Top-500           (77% precision)
  T2 High       Stage-1 501-2000          (64% precision)
  T3 POS Alert  pos_bucket >= B1, rank > 2000  (business rule override)
  T4 Watch      Stage-1 2001-5000
"""

from __future__ import annotations

import sys
from pathlib import Path
from datetime import datetime

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).parent.parent))

from score002.config import (
    EW_MODEL_FEATURES, EW_SHOCK_MODE_FEATURES,
    EW_POS_FEATURE_COLS, EW_BEHAVIORAL_FEATURE_COLS,
    EW_SCORE_MONTH, EW_REGISTRY_DIR,
)
from score002.panel import build_pair
from score002.model import load_model
from score002.pos_features import POS_MANIFEST

SCORE_VERSION     = "0.20.0"   # live model: R1 recipe, 27 features, raw score, rank tiers (previous live version 0.12.0; rollback: set back)
OUTPUT_DIR        = Path(__file__).parent / "outputs"

# POS Alert rule: accounts with pos_bucket >= this AND s1_rank > POS_RANK_FLOOR
# are promoted to a separate POS Alert tier regardless of model rank.
POS_ALERT_BUCKET  = 1     # B1 and above
POS_RANK_FLOOR    = 2000  # only promote accounts the model ranked below this

CONTEXT_COLS = [
    "account_no", "state", "branch", "rm_name", "group_id",
    "balance", "demand", "period_months", "loan_age_days",
    "payment_ratio", "no_payment_flag", "partial_payment_flag",
    "no_payment_flag_lag1", "no_payment_flag_lag2", "no_payment_flag_lag3",
    "consecutive_nonpay", "positive_pay_streak",
    "pos_bucket", "pos_dpd",
    "group_delinquency_rate", "group_max_dpd", "group_any_b2plus",
    "branch_overdue_rate", "rm_recovery_rate",
]


def _detect_scoring_mode(score_df: pd.DataFrame) -> tuple[str, str]:
    """
    Pre-scoring diagnostic: determine which scoring mode to use.

    Returns (mode, description) where mode is one of:
      'normal'        — POS available, no portfolio-wide shock
      'pos_absent'    — POS feed missing for EW_SCORE_MONTH
      'shock'         — behavioral collapse detected (no_payment rate > 2x trailing avg)
      'dual_degraded' — both POS absent AND shock detected
    """
    # POS availability: check whether EW_SCORE_MONTH is in the POS manifest
    pos_available = EW_SCORE_MONTH in POS_MANIFEST

    # Shock detection: compare current no_payment_flag rate vs trailing 3-month lag average
    npf_cur  = pd.to_numeric(score_df.get("no_payment_flag",    pd.Series(np.nan, index=score_df.index)), errors="coerce")
    npf_lag1 = pd.to_numeric(score_df.get("no_payment_flag_lag1", pd.Series(np.nan, index=score_df.index)), errors="coerce")
    npf_lag2 = pd.to_numeric(score_df.get("no_payment_flag_lag2", pd.Series(np.nan, index=score_df.index)), errors="coerce")
    npf_lag3 = pd.to_numeric(score_df.get("no_payment_flag_lag3", pd.Series(np.nan, index=score_df.index)), errors="coerce")

    rate_cur  = npf_cur.mean()
    lag_rates = pd.Series([npf_lag1.mean(), npf_lag2.mean(), npf_lag3.mean()]).dropna()
    trailing_avg = lag_rates.mean() if len(lag_rates) > 0 else np.nan

    shock_detected = (
        not np.isnan(trailing_avg)
        and trailing_avg > 0
        and rate_cur > 2.0 * trailing_avg
    )

    if not pos_available and shock_detected:
        mode = "dual_degraded"
        desc = (f"POS absent + behavioral shock (no_pay rate {rate_cur:.1%} vs "
                f"trailing avg {trailing_avg:.1%})")
    elif not pos_available:
        mode = "pos_absent"
        desc = f"POS feed not available for {EW_SCORE_MONTH} — dpd lags active as fallback"
    elif shock_detected:
        mode = "shock"
        desc = (f"Behavioral shock detected: no_pay rate {rate_cur:.1%} vs "
                f"trailing avg {trailing_avg:.1%} (>{2*trailing_avg:.1%} threshold)")
    else:
        mode = "normal"
        desc = (f"Normal — POS available, no shock "
                f"(no_pay rate {rate_cur:.1%} vs trailing avg "
                f"{trailing_avg:.1%}" + (f", threshold {2*trailing_avg:.1%})" if not np.isnan(trailing_avg) else ")"))

    return mode, desc


CALIB_DIR = EW_REGISTRY_DIR / SCORE_VERSION


def _load_calibrators():
    """Isotonic calibrators (raw score -> real observed probability), fitted and verified across 8 months.
    Returns (iso_current, iso_overdue); either may be None if its file is missing, degrading gracefully."""
    import joblib
    out = {}
    for key, fname in (("current", "calibration_current.joblib"), ("overdue", "calibration_overdue.joblib")):
        p = CALIB_DIR / fname
        out[key] = joblib.load(p) if p.exists() else None
    return out["current"], out["overdue"]


def _add_reasons(df: pd.DataFrame, model_obj, features: list[str]) -> None:
    """In place: top_reasons for High/Medium rows of df, '' elsewhere. Never raises; scoring must not fail on this."""
    flagged = df["risk_tier"].isin(["High Risk", "Medium Risk"])
    df["top_reasons"] = ""
    if not flagged.any():
        return
    try:
        from score002.reasons import shap_top_reasons
        avail_feats = [f for f in features if f in df.columns]
        df.loc[flagged, "top_reasons"] = shap_top_reasons(model_obj, df.loc[flagged], avail_feats, k=3)
        print(f"    reasons computed for {int(flagged.sum()):,} High/Medium rows")
    except Exception as e:
        print(f"    [WARN] reason computation skipped ({e})")


def _score_overdue_segment(base_model, base_features, iso_overdue, exclude_accounts: set) -> pd.DataFrame:
    """Accounts that are overdue but still have a tracked payment status (bank bucket SMA0/1/2) -- never part of
    the current-population training data, scored and banded on their OWN calibration (High >= 0.80, everything
    else Medium: this population has no honest Low segment, confirmed on 8 independent months)."""
    full = build_pair(EW_SCORE_MONTH, EW_SCORE_MONTH, current_only=False)
    full = full[~full["account_no"].astype(str).isin(exclude_accounts)].copy()
    sma = full[full["bank_bucket"].astype(str).str.lower().isin(["sma0", "sma1", "sma2"])].copy()
    print(f"    overdue-tracked (SMA0/1/2) accounts found: {len(sma):,}")
    if len(sma) == 0 or iso_overdue is None:
        if iso_overdue is None:
            print("    [WARN] overdue calibrator not found; segment skipped")
        return sma.iloc[0:0]
    avail = [f for f in base_features if f in sma.columns]
    sma["ew_risk_score"] = base_model.predict_proba(sma[avail])[:, 1]
    prob = iso_overdue.predict(sma["ew_risk_score"].values)
    from score002.model import threshold_tiers
    sma["risk_tier"] = threshold_tiers(prob, high=0.80, medium=None)   # no Low for this population
    sma["ew_risk_rank"] = sma["ew_risk_score"].rank(ascending=False, method="first").astype(int)
    sma["scoring_mode"] = "overdue_tracked"
    sma["segment"] = "Overdue-tracked"
    _add_reasons(sma, base_model, avail)
    for t in ("High Risk", "Medium Risk"):
        print(f"    {t}: {int((sma['risk_tier'] == t).sum()):,}")
    return sma


def _finish_raw(score_df: pd.DataFrame, active_model=None, active_features=None, base_model=None, base_features=None) -> None:
    """Threshold-tier output for raw-score models: bands are decided by a calibrated probability threshold, not a
    fixed list size, so the count flagged each run reflects reality rather than an assumed capacity.
    Current population: High >= 0.80, Medium 0.50-0.80, Low < 0.50 (all three real; current population, 8 months).
    Overdue-tracked population (segment, scored separately below): High >= 0.80, Medium = everything else (no Low)."""
    iso_current, iso_overdue = _load_calibrators()
    score_df["segment"] = "Current"
    if iso_current is not None:
        prob = iso_current.predict(score_df["ew_risk_score"].values)
        from score002.model import threshold_tiers
        score_df["risk_tier"] = threshold_tiers(prob, high=0.80, medium=0.50)
    else:
        print("  [WARN] current calibrator not found; falling back to rank tiers")
        from score002.config import LEAN_TIERS
        from score002.model import rank_tiers
        score_df["risk_tier"] = rank_tiers(score_df["ew_risk_score"].values, LEAN_TIERS["high"], LEAN_TIERS["medium"])

    print(f"\n  Threshold tiers, current population (High >= 0.80, Medium 0.50-0.80 calibrated probability):")
    for t in ("High Risk", "Medium Risk", "Low Risk"):
        print(f"    {t}: {int((score_df['risk_tier'] == t).sum()):,}")
    _add_reasons(score_df, active_model, active_features or [])

    print(f"\n  Scoring the overdue-tracked segment (own calibration, no fixed size) ...")
    sma = _score_overdue_segment(base_model or active_model, base_features or active_features or [], iso_overdue,
                                 exclude_accounts=set(score_df["account_no"].astype(str)))

    combined = pd.concat([score_df, sma], ignore_index=True) if len(sma) else score_df

    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    out_path = OUTPUT_DIR / f"EW_RiskList_{EW_SCORE_MONTH}_{SCORE_VERSION}_{datetime.today().strftime('%Y%m%d')}.xlsx"
    out_cols = ["segment", "ew_risk_rank", "ew_risk_score", "risk_tier", "scoring_mode", "top_reasons"] + [c for c in CONTEXT_COLS if c in combined.columns]
    out_df = combined[out_cols].sort_values(["segment", "ew_risk_rank"]).reset_index(drop=True)
    out_df["ew_risk_score"] = out_df["ew_risk_score"].round(6)
    with pd.ExcelWriter(out_path, engine="openpyxl") as writer:
        out_df[out_df["risk_tier"].isin(["High Risk", "Medium Risk"])].to_excel(writer, sheet_name="Action List (High + Medium)", index=False)
        out_df[out_df["risk_tier"] == "High Risk"].to_excel(writer, sheet_name="High", index=False)
        out_df[out_df["risk_tier"] == "Medium Risk"].to_excel(writer, sheet_name="Medium", index=False)
        out_df.to_excel(writer, sheet_name="Full Risk List", index=False)
    print(f"\n  Written: {out_path}")
    print(f"  Combined tiers (both segments): {out_df['risk_tier'].value_counts().to_dict()}")


def main():
    print("\n" + "=" * 70)
    print(f"  SCORE002  EARLY WARNING  v{SCORE_VERSION}  scoring run")
    print(f"  Scoring month: {EW_SCORE_MONTH}")
    print(f"  Run date: {datetime.today().strftime('%Y-%m-%d %H:%M')}")
    print("=" * 70)

    # ── 1. Load model ─────────────────────────────────────────────────────────
    print(f"\n[1/5] Loading model v{SCORE_VERSION} ...")
    model, artifact = load_model(SCORE_VERSION)
    print(f"  Features: {len(artifact.features)}  "
          f"Test AUC: {artifact.test_metrics['roc_auc']}  "
          f"AP: {artifact.test_metrics['avg_precision']}")

    # ── 2. Build feature panel ────────────────────────────────────────────────
    print(f"\n[2/5] Building feature panel for {EW_SCORE_MONTH} ...")
    score_df = build_pair(EW_SCORE_MONTH, EW_SCORE_MONTH, current_only=True)
    print(f"  Accounts to score: {len(score_df):,}")

    # ── 3. Pre-scoring diagnostic (v0.11.0) ───────────────────────────────────
    print(f"\n[3/5] Pre-scoring diagnostic ...")
    scoring_mode, mode_desc = _detect_scoring_mode(score_df)
    print(f"  Scoring mode: {scoring_mode.upper()}")
    print(f"  {mode_desc}")

    # Select feature set and model based on mode
    if scoring_mode in ("shock", "dual_degraded"):
        # Load shock sub-model; zero out behavioral features
        print(f"  Loading shock-mode sub-model ({SCORE_VERSION}-shock) ...")
        try:
            shock_model, shock_art = load_model(f"{SCORE_VERSION}-shock")
            active_model    = shock_model
            active_art      = shock_art
            active_features = list(shock_art.features)   # the model's own stored list, not the (possibly newer) config
        except Exception as e:
            print(f"  [WARN] Shock sub-model not found ({e}); falling back to normal model with shock features")
            active_model    = model
            active_art      = artifact
            active_features = EW_SHOCK_MODE_FEATURES
        # Zero behavioral features so normal model also behaves safely in shock fallback
        for col in EW_BEHAVIORAL_FEATURE_COLS:
            if col in score_df.columns:
                score_df[col] = np.nan
        print(f"  Behavioral features zeroed (NaN): {len(EW_BEHAVIORAL_FEATURE_COLS)} cols")
    else:
        active_model    = model
        active_art      = artifact
        active_features = list(artifact.features)   # the model's own stored list, not the (possibly newer) config

    if scoring_mode in ("pos_absent", "dual_degraded"):
        # POS feed unavailable — null all POS features; dpd_lag1/dpd_lag2 remain
        for col in EW_POS_FEATURE_COLS:
            if col in score_df.columns:
                score_df[col] = np.nan
        print(f"  POS features zeroed (NaN): {len(EW_POS_FEATURE_COLS)} cols")
        print(f"  dpd_lag1/dpd_lag2 active as demand-file fallback")

    score_df["scoring_mode"] = scoring_mode

    # ── 4. Score + tier assignment ────────────────────────────────────────────
    print(f"\n[4/5] Scoring and assigning tiers (mode={scoring_mode}) ...")
    avail   = [f for f in active_features if f in score_df.columns]
    missing = [f for f in active_features if f not in score_df.columns]
    if missing:
        print(f"  [WARN] Missing features: {missing}")

    score_df["ew_risk_score"] = active_model.predict_proba(score_df[avail])[:, 1]
    score_df["ew_risk_rank"]  = score_df["ew_risk_score"].rank(
        ascending=False, method="first"
    ).astype(int)

    # v0.20.0: raw (uncalibrated) models are tiered by rank (LEAN_TIERS), not by probability thresholds
    if getattr(active_art, "score_type", "calibrated") == "raw":
        _finish_raw(score_df, active_model=active_model, active_features=avail, base_model=model, base_features=list(artifact.features))
        return

    # POS Alert override — B1+ accounts the model ranked below POS_RANK_FLOOR
    pos_numeric = pd.to_numeric(score_df["pos_bucket"], errors="coerce").fillna(0)
    pos_alert_mask = (
        (pos_numeric >= POS_ALERT_BUCKET) &
        (score_df["ew_risk_rank"] > POS_RANK_FLOOR)
    )
    n_pos_alert = int(pos_alert_mask.sum())

    # Assign final tier
    def assign_tier(row):
        rank = row["ew_risk_rank"]
        if rank <= 500:
            return "T1: Critical"
        elif rank <= 2000:
            return "T2: High"
        elif pos_numeric[row.name] >= POS_ALERT_BUCKET:
            return "T3: POS Alert"
        elif rank <= 5000:
            return "T4: Watch"
        else:
            return "T5: Low"

    score_df["risk_tier"] = score_df.apply(assign_tier, axis=1)

    # Tier summary
    tier_order = ["T1: Critical", "T2: High", "T3: POS Alert", "T4: Watch", "T5: Low"]
    tier_counts = score_df["risk_tier"].value_counts()
    print(f"\n  Tier distribution:")
    for tier in tier_order:
        cnt = int(tier_counts.get(tier, 0))
        print(f"    {tier}: {cnt:,}")

    print(f"\n  POS Alert rule: {n_pos_alert:,} accounts promoted "
          f"(pos_bucket >= B{POS_ALERT_BUCKET}, model rank > {POS_RANK_FLOOR:,})")

    # Score distribution
    print(f"\n  Score stats (Stage-1):")
    for label, q in [("Mean", None), ("P50", 0.50), ("P90", 0.90), ("P95", 0.95), ("P99", 0.99), ("Max", None)]:
        val = score_df["ew_risk_score"].mean() if label == "Mean" else \
              score_df["ew_risk_score"].max()  if label == "Max"  else \
              score_df["ew_risk_score"].quantile(q)
        print(f"    {label}: {val:.4f}")

    # ── 5. Write output ───────────────────────────────────────────────────────
    print(f"\n[5/5] Writing output ...")
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    date_str = datetime.today().strftime("%Y%m%d")
    out_path = OUTPUT_DIR / f"EW_RiskList_{EW_SCORE_MONTH}_{SCORE_VERSION}_{date_str}.xlsx"

    out_cols = (
        ["ew_risk_rank", "ew_risk_score", "risk_tier", "scoring_mode"]
        + [c for c in CONTEXT_COLS if c in score_df.columns]
    )
    out_df = (
        score_df[out_cols]
        .sort_values(["risk_tier", "ew_risk_rank"])
        .reset_index(drop=True)
    )
    out_df["ew_risk_score"] = out_df["ew_risk_score"].round(4)

    # Separate tier DataFrames
    t1 = out_df[out_df["risk_tier"] == "T1: Critical"]
    t2 = out_df[out_df["risk_tier"] == "T2: High"]
    t3 = out_df[out_df["risk_tier"] == "T3: POS Alert"].sort_values("pos_bucket", ascending=False)
    t4 = out_df[out_df["risk_tier"] == "T4: Watch"]

    with pd.ExcelWriter(out_path, engine="openpyxl") as writer:
        # Combined action list: T1 + T2 + T3 sorted by tier then rank
        action_list = pd.concat([t1, t2, t3], ignore_index=True)
        action_list.to_excel(writer, sheet_name="Action List (T1+T2+T3)", index=False)

        # Individual tier sheets
        t1.to_excel(writer, sheet_name="T1 Critical (Top-500)",   index=False)
        t2.to_excel(writer, sheet_name="T2 High (501-2000)",       index=False)
        t3.to_excel(writer, sheet_name="T3 POS Alert (B1+ missed)", index=False)
        t4.to_excel(writer, sheet_name="T4 Watch (2001-5000)",     index=False)

        # Full ranked list
        out_df.sort_values("ew_risk_rank").to_excel(writer, sheet_name="Full Risk List", index=False)

        # Branch summary — includes POS alert count
        branch_summary = (
            score_df.groupby("branch").agg(
                total_accounts =("account_no",   "count"),
                t1_critical    =("risk_tier",    lambda x: (x == "T1: Critical").sum()),
                t2_high        =("risk_tier",    lambda x: (x == "T2: High").sum()),
                t3_pos_alert   =("risk_tier",    lambda x: (x == "T3: POS Alert").sum()),
                avg_score      =("ew_risk_score","mean"),
                max_score      =("ew_risk_score","max"),
            )
            .assign(total_flagged=lambda d: d["t1_critical"] + d["t2_high"] + d["t3_pos_alert"])
            .round(4)
            .sort_values("total_flagged", ascending=False)
            .reset_index()
        )
        branch_summary.to_excel(writer, sheet_name="Branch Summary", index=False)

        # RM summary
        rm_summary = (
            score_df.groupby("rm_name").agg(
                total_accounts =("account_no",   "count"),
                t1_critical    =("risk_tier",    lambda x: (x == "T1: Critical").sum()),
                t2_high        =("risk_tier",    lambda x: (x == "T2: High").sum()),
                t3_pos_alert   =("risk_tier",    lambda x: (x == "T3: POS Alert").sum()),
                avg_score      =("ew_risk_score","mean"),
            )
            .assign(total_flagged=lambda d: d["t1_critical"] + d["t2_high"] + d["t3_pos_alert"])
            .round(4)
            .sort_values("total_flagged", ascending=False)
            .reset_index()
        )
        rm_summary.to_excel(writer, sheet_name="RM Summary", index=False)

        # ── v0.9.0: Group Contagion Alert ─────────────────────────────────────
        # Groups where delinquency rate rose THIS month vs last month.
        # These are contagion triggers — action is a group meeting, not individual RM calls.
        gdr_delta = pd.to_numeric(score_df.get("group_delinquency_rate_delta",
                                               pd.Series(np.nan, index=score_df.index)),
                                  errors="coerce")
        gdr_cur   = pd.to_numeric(score_df.get("group_delinquency_rate",
                                               pd.Series(np.nan, index=score_df.index)),
                                  errors="coerce")

        # Group-level aggregation: flag groups that are actively deteriorating
        if "group_id" in score_df.columns:
            grp_contagion = (
                score_df.assign(
                    gdr_delta=gdr_delta,
                    gdr_cur=gdr_cur,
                )
                .groupby("group_id").agg(
                    branch          =("branch",        "first"),
                    rm_name         =("rm_name",       "first"),
                    group_size      =("group_id",      "count"),
                    group_delinquency_rate=("gdr_cur", "first"),
                    group_delinquency_rate_delta=("gdr_delta", "first"),
                    members_in_t1   =("risk_tier", lambda x: (x == "T1: Critical").sum()),
                    members_in_t2   =("risk_tier", lambda x: (x == "T2: High").sum()),
                    members_in_t3   =("risk_tier", lambda x: (x == "T3: POS Alert").sum()),
                    avg_ew_score    =("ew_risk_score", "mean"),
                    max_ew_score    =("ew_risk_score", "max"),
                )
                .reset_index()
            )
            # Contagion alert: group rate rising AND rate is meaningfully high (>5%)
            contagion_mask = (
                (grp_contagion["group_delinquency_rate_delta"] > 0.0) &
                (grp_contagion["group_delinquency_rate"] > 0.05)
            )
            group_contagion_alert = (
                grp_contagion[contagion_mask]
                .sort_values("group_delinquency_rate_delta", ascending=False)
                .reset_index(drop=True)
                .round(4)
            )
            n_contagion_groups = len(group_contagion_alert)
            group_contagion_alert.to_excel(writer, sheet_name="Group Contagion Alert", index=False)
        else:
            n_contagion_groups = 0

        # ── v0.9.0: Branch Deterioration Alert ────────────────────────────────
        # Branches where overdue rate rose THIS month vs last month.
        # Action target is the branch manager / regional head, not individual accounts.
        bor_delta = pd.to_numeric(score_df.get("branch_overdue_rate_delta",
                                               pd.Series(np.nan, index=score_df.index)),
                                  errors="coerce")
        bor_cur   = pd.to_numeric(score_df.get("branch_overdue_rate",
                                               pd.Series(np.nan, index=score_df.index)),
                                  errors="coerce")

        branch_detn = (
            score_df.assign(bor_delta=bor_delta, bor_cur=bor_cur)
            .groupby("branch").agg(
                rm_name              =("rm_name",      "first"),
                state                =("state",        "first"),
                total_accounts       =("account_no",   "count"),
                branch_overdue_rate  =("bor_cur",      "first"),
                branch_overdue_rate_delta=("bor_delta","first"),
                members_flagged      =("risk_tier",    lambda x: (x.isin(
                    ["T1: Critical","T2: High","T3: POS Alert"])).sum()),
                avg_ew_score         =("ew_risk_score","mean"),
            )
            .reset_index()
        )
        # Calibrated thresholds (grid search Oct-2026): 2x lift target not
        # achievable under 15K; best available: bor>0.35 + delta>0.03 -> 9.5K
        # accounts, 69 branches, DR=8.32% (1.9x vs 4.30% baseline).
        detn_mask = (
            (branch_detn["branch_overdue_rate_delta"] > 0.03) &
            (branch_detn["branch_overdue_rate"] > 0.35)
        )
        branch_detn_alert = (
            branch_detn[detn_mask]
            .sort_values("branch_overdue_rate_delta", ascending=False)
            .reset_index(drop=True)
            .round(4)
        )
        n_detn_branches = len(branch_detn_alert)
        branch_detn_alert.to_excel(writer, sheet_name="Branch Deterioration Alert", index=False)

    print(f"\n  Output: {out_path.name}")
    print(f"  Sheets: Action List | T1 Critical | T2 High | T3 POS Alert | T4 Watch |")
    print(f"          Full Risk List | Branch | RM | Group Contagion Alert | Branch Deterioration Alert")
    print(f"\n  Flagged accounts summary:")
    print(f"    T1 Critical  (field visit):        {len(t1):>6,}")
    print(f"    T2 High      (RM call):             {len(t2):>6,}")
    print(f"    T3 POS Alert (soft outreach):       {len(t3):>6,}")
    print(f"    Total action list:                  {len(action_list):>6,}")
    print(f"\n  Causal alert outputs:")
    print(f"    Group Contagion Alert:              {n_contagion_groups:>6,} groups  (group meeting)")
    print(f"    Branch Deterioration Alert:         {n_detn_branches:>6,} branches (branch mgr review)")

    print("\n" + "=" * 70)
    print(f"  SCORE002 v{SCORE_VERSION} SCORING COMPLETE")
    print(f"  Scoring mode: {scoring_mode.upper()}")
    print(f"  {EW_SCORE_MONTH} risk list -> {out_path}")
    print("=" * 70)


if __name__ == "__main__":
    main()
