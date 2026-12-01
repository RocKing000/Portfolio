"""
SCORE002 — Early Warning Detection
Microfinance JLG (joint-liability group) lending portfolio.

Model: predicts P(account goes delinquent next month)
Population: current accounts with dpd=0 at observation date
Label: dpd > 0 in the following month's demand file
"""

from __future__ import annotations

import os
from pathlib import Path

# ---------------------------------------------------------------------------
# Paths
# ---------------------------------------------------------------------------
# Set SCORE002_DATA_ROOT to point at your own monthly demand-file directory.
DATA_ROOT = Path(os.environ.get("SCORE002_DATA_ROOT", "./data/demand"))

# Full monthly file manifest — one demand snapshot per month. File names below
# are placeholders; point each entry at your own monthly extract.
EW_DATA_MANIFEST: dict[str, Path] = {
    "2025-10": DATA_ROOT / "demand_2025_10.xlsx",
    "2025-11": DATA_ROOT / "demand_2025_11.xlsx",
    "2025-12": DATA_ROOT / "demand_2025_12.xlsx",
    "2026-01": DATA_ROOT / "demand_2026_01.xlsx",
    "2026-02": DATA_ROOT / "demand_2026_02.xlsx",
    "2026-03": DATA_ROOT / "demand_2026_03.xlsx",
    "2026-04": DATA_ROOT / "demand_2026_04.xlsx",
    "2026-05": DATA_ROOT / "demand_2026_05.xlsx",
    "2026-06": DATA_ROOT / "demand_2026_06.xlsx",
    "2026-07": DATA_ROOT / "demand_2026_07.xlsx",
    "2026-08": DATA_ROOT / "demand_2026_08.xlsx",
    "2026-09": DATA_ROOT / "demand_2026_09.xlsb",
}

# ---------------------------------------------------------------------------
# Training / validation / test splits (consecutive T -> T+1 pairs)
# ---------------------------------------------------------------------------
# v0.19.0 split: Jun->Jul folded into training (9 pairs); test stays Jul->Aug
# Train: 9 pairs Oct-25->Nov through Jun->Jul
# Val:   Jun->Jul (same as last training pair — used for calibration reporting only)
# Test:  Jul->Aug (untouched; the honest evaluation set)
EW_TRAIN_PAIRS = [
    ("2025-10", "2025-11"),
    ("2025-11", "2025-12"),
    ("2025-12", "2026-01"),
    ("2026-01", "2026-02"),
    ("2026-02", "2026-03"),
    ("2026-03", "2026-04"),
    ("2026-04", "2026-05"),
    ("2026-05", "2026-06"),
    ("2026-06", "2026-07"),   # v0.19.0: added — was validation pair in v0.18.0
]
EW_TRAIN_PAIRS_V19 = EW_TRAIN_PAIRS      # frozen alias: the pair list v0.19.0 was trained on

# v0.20.0 training window (R1 recipe): 2026 observation months only, 2025 months are lookback history, not training rows.
# Outcome months up to AS_OF_LABEL_MONTH only, so the next outcome month (Aug) stays unseen by training.
TRAIN_FLOOR_OBS      = "2026-01"   # first observation month used as a training row
AS_OF_LABEL_MONTH    = "2026-07"   # last outcome month allowed in training (obs Jun -> Jul is the last pair)
TRAIN_WINDOW_MONTHS  = 6           # rolling window length (observation months)
LEAN_TIERS = dict(high=1000, medium=2500)   # rank tiers for raw scores: top 1,000 High, next 2,500 Medium


def _next_month(m: str) -> str:
    y, mo = int(m[:4]), int(m[5:7])
    y, mo = (y + 1, 1) if mo == 12 else (y, mo + 1)
    return f"{y:04d}-{mo:02d}"


def train_pairs(as_of_label_month: str = AS_OF_LABEL_MONTH, floor: str = TRAIN_FLOOR_OBS,
                window: int | None = TRAIN_WINDOW_MONTHS) -> list[tuple[str, str]]:
    """Consecutive (T, T+1) pairs from `floor` while the outcome month T+1 <= `as_of_label_month`; last `window` pairs."""
    pairs, m = [], floor
    while _next_month(m) <= as_of_label_month:
        pairs.append((m, _next_month(m)))
        m = _next_month(m)
    return pairs[-window:] if window else pairs


EW_VAL_PAIR    = ("2026-06", "2026-07")   # same as last training pair (calibration only; not for HPO)
EW_TEST_PAIR   = ("2026-07", "2026-08")   # never touched during training decisions
EW_SCORE_MONTH = "2026-08"               # scoring run: predict Sep 2026

# ---------------------------------------------------------------------------
# Model features for early warning
# dpd is 0 by definition for current accounts but included so the model
# works on early-delinquent accounts too.
# ---------------------------------------------------------------------------
_EW_FEATURES_FULL_57 = [
    # Loan fundamentals
    "balance",
    "period_months",
    "loan_age_days",
    "remaining_tenure_days",        # v0.8.4: days to EMI end date — near-maturity risk signal
    # Payment behaviour — KEY early-warning signals
    "payment_ratio",                # Cohen's d=1.02; capped at 1.0
    "no_payment_flag",              # Cohen's d=1.01 — strongest single predictor
    "neft_fail_flag",               # v0.8.4/v0.8.5 fixed: failed auto-debit (Y=1, -=0)
    # Payment history lags
    "no_payment_flag_lag1",         # Cohen's d=0.49
    "no_payment_flag_lag2",         # Cohen's d=0.42
    "no_payment_flag_lag3",         # Cohen's d=0.29; T-3 history
    "payment_trend",                # Cohen's d=0.63
    "consecutive_nonpay",           # Cohen's d=0.44; max=3
    "positive_pay_streak",          # Cohen's d=0.47; max=3
    # v0.13.0: Payment regime features — detect sudden first-miss from stable paying history
    "payment_regime",               # 0=EARLY(<90d), 1=STABLE_PAY(2+mo paid), 2=STABLE_NONPAY(2+mo missed), 3=VOLATILE
    "regime_change_flag",           # 1 if stable payer (lag1=0,lag2=0) suddenly misses — silent defaulter signal
    "regime_duration",              # months in current regime (streak length +1 for current month)
    # Group / social capital signals
    "group_size",
    "group_delinquency_rate",       # Cohen's d=0.51
    "group_max_dpd",                # Cohen's d=0.35; capped at 360
    "group_any_b2plus",             # Cohen's d=0.45
    # POS features
    "pos_bucket",                   # Cohen's d=0.79; scale 0–5 (v0.8.4 fix)
    "pos_dpd",                      # Cohen's d=0.85; POS system's own DPD
    # Branch / geography portfolio quality
    "branch_overdue_rate",          # Cohen's d=0.44
    # Relationship manager quality
    "rm_recovery_rate",             # Cohen's d=0.52
    "rm_portfolio_dpd_rate",        # Cohen's d=0.46
    "rm_portfolio_dpd_rate_delta",  # v0.15.0: RM portfolio deteriorating NOW
    # Geography (ordinal encoded)
    "state",
    "branch",
    # Interaction features
    "pos_bucket_x_no_payment",      # Cohen's d=0.82
    "streak_x_loan_age",            # Cohen's d=0.32
    # v0.8.6: POS transition + cross-system signal + geographic bias fix
    "pos_bucket_delta",             # B0->B1 transition this month (positive = deteriorating)
    "pos_bucket_x_payment_ratio",   # B1 in POS but paying in demand = hidden stress
    "branch_relative_payment_ratio",# account payment vs branch avg — reduces geo spillover bias
    # v0.9.0: Causal contagion deltas — deteriorating NOW vs chronically stressed
    "group_delinquency_rate_delta", # group rate this month minus last month — contagion trigger
    "branch_overdue_rate_delta",    # branch rate this month minus last month — branch deterioration
    # v0.10.0: Lifecycle coordinate features
    "lifecycle_stage",              # loan_age_months/period_months — arc position (NaN Nov/Dec-25)
    # v0.15.0: Peer deviation — account vs group peers within observation month
    "payment_ratio_deviation",      # account payment_ratio - group mean; negative = worse than peers
    "no_payment_deviation",         # account no_payment_flag - group mean; positive = more likely to miss
    # v0.15.0: Top SHAP cross-axis interaction (rank 1, A1×A4)
    "payment_ratio_x_group_delinquency",  # payment_ratio × group_delinquency_rate
    # v0.16.0: SHAP-validated cross-axis interactions (ranks 2–8)
    "payment_ratio_x_branch_relative",    # A1×A5: rank 2
    "group_delinquency_x_branch_relative",# A4×A5: rank 3
    "rm_dpd_x_branch_relative",           # A7×A5: rank 4
    "streak_x_group_delinquency",         # A2×A4: rank 7 — stable payer in stressed group
    "branch_overdue_x_rm_recovery",       # A5×A7: rank 8
    # v0.12.0: Customer demographics (from a customer-details reference file; ~41% coverage)
    "customer_age",                 # continuous; NaN for unmatched accounts (HGBC handles natively)
    "occupation_risk_group",        # ordinal 0–3: 0=unknown, 1=low, 2=medium, 3=high (empirical default rates)
    # v0.17.0 Phase 1: extended lag history
    "no_payment_flag_lag4",         # T-4 miss history (12-month window now available)
    "no_payment_flag_lag5",         # T-5 miss history
    # v0.17.0 Phase 1: within-group distributional features
    "group_payment_ratio_std",      # payment dispersion within group — "weakest link" proxy
    "group_payment_ratio_min",      # minimum payment ratio in group — stress floor
    "group_peer_rank",              # percentile rank within group (0=worst payer, 1=best payer)
    # v0.17.0 Phase 1: second-degree contagion (cross-group, same branch)
    "branch_nongroup_delinquency_rate",  # branch overdue rate excluding this account's own group
    # v0.17.0 Phase 1: time-weighted 6-month payment ratio
    "payment_ratio_6m",             # exponentially weighted 6m payment ratio (35/25/15/10/8/7 weights)
    # v0.17.0 Phase 1: velocity and change-detection features
    "group_delinquency_rate_delta2",  # second derivative of group delinquency (acceleration)
    "payment_volatility_3m",          # std of last 3 months payment ratio — erratic behavior signal
    "payment_ratio_vs_6m",            # current payment ratio minus 6m weighted mean (CUSUM proxy)
    # v0.17.0 Phase 1: excess payment proxy
    "excess_payment_proxy",           # consistent full-pay + B0 POS = financially healthy signal
    # Dropped vs v0.8.4: bucket_ord (100% B0 in EW pop), npa_flag_binary (100% 0),
    # loan_age_days_missing (100% 0), demand (Cohen's d=0.017)
]

# Frozen 57-feature list: what registry model v0.19.0 (and earlier) was trained on.
# Needed to read old models, to reproduce past experiments and to run the v0.19.0 regression test.
EW_MODEL_FEATURES_V19 = list(_EW_FEATURES_FULL_57)

# Features removed from the model's input list (feature-reduction review, no-retrain ablation:
# holding all 12 at a constant left AUC/AP/top-K precision unchanged on six rolling folds).
# They are NOT removed from the panel: gate rules, filters and contagion code still read several of them.
# Takes effect on the next retrain; registry models trained earlier keep scoring with their own stored
# feature list (artifact.features).
EW_FEATURES_REMOVED = [
    "rm_portfolio_dpd_rate_delta",
    "group_any_b2plus",
    "group_delinquency_rate_delta",
    "regime_change_flag",
    "group_delinquency_rate_delta2",
    "neft_fail_flag",
    "no_payment_flag",
    "payment_regime",
    "excess_payment_proxy",
    "no_payment_flag_lag2",
    "period_months",
    "no_payment_flag_lag1",
]
# Second group: the 18 features the R1 candidate already dropped (cluster pruning, demographics, extra lags).
# R1 matched or beat the 57-feature model in the six-fold evaluation, so these are dropped as well.
# Retrain list = 57 - 12 - 18 = 27 features.
EW_FEATURES_REMOVED_R1 = [
    # cluster pruning (13)
    "lifecycle_stage", "streak_x_loan_age", "group_max_dpd", "group_delinquency_x_branch_relative",
    "payment_ratio_x_group_delinquency", "streak_x_group_delinquency", "payment_ratio_x_branch_relative",
    "rm_recovery_rate", "pos_bucket_delta", "pos_bucket_x_no_payment", "no_payment_deviation",
    "group_payment_ratio_std", "consecutive_nonpay",
    # demographics (2)
    "customer_age", "occupation_risk_group",
    # extra lag flags (3)
    "no_payment_flag_lag3", "no_payment_flag_lag4", "no_payment_flag_lag5",
]
EW_FEATURES_REMOVED_ALL = EW_FEATURES_REMOVED + EW_FEATURES_REMOVED_R1
EW_MODEL_FEATURES = [f for f in _EW_FEATURES_FULL_57 if f not in EW_FEATURES_REMOVED_ALL]

# ---------------------------------------------------------------------------
# Resilience: POS feature list (set to NaN when POS feed unavailable)
# ---------------------------------------------------------------------------
EW_POS_FEATURE_COLS = [
    "pos_bucket", "pos_dpd",
    "pos_bucket_delta", "pos_bucket_x_no_payment", "pos_bucket_x_payment_ratio",
    "pos_bucket_lag1",
]

# ---------------------------------------------------------------------------
# Resilience: Behavioral features (collapse under portfolio-wide payment shock)
# ---------------------------------------------------------------------------
EW_BEHAVIORAL_FEATURE_COLS = [
    "no_payment_flag", "no_payment_flag_lag1", "no_payment_flag_lag2", "no_payment_flag_lag3",
    "payment_ratio", "payment_ratio_lag1",
    "payment_trend",
    "consecutive_nonpay", "positive_pay_streak",
    "neft_fail_flag",
    "streak_x_loan_age",            # depends on streak
    "branch_relative_payment_ratio",# compares to branch avg payment
    "pos_bucket_x_no_payment",      # interaction with behavioral
    "payment_regime",               # derived from behavioral lags
    "regime_change_flag",           # derived from behavioral lags
    "regime_duration",              # derived from behavioral streaks
]

# ---------------------------------------------------------------------------
# Shock-mode feature set: behavioral signals stripped, structural/group/POS only
# Used when portfolio-wide payment shock detected (no_payment_flag rate > 2x trailing avg)
# ---------------------------------------------------------------------------
EW_SHOCK_MODE_FEATURES = [
    f for f in EW_MODEL_FEATURES
    if f not in EW_BEHAVIORAL_FEATURE_COLS
]

# Label column
EW_LABEL_COL = "label_ew_not_paid"  # deposit_status-based; matches actual_not_paid evaluation

# Monitoring
EW_PSI_ALERT   = 0.20
EW_PSI_WARNING = 0.10

# Model registry
EW_REGISTRY_DIR = Path(os.environ.get("SCORE002_REGISTRY_DIR", str(Path(__file__).parent / "model_registry")))

# ---------------------------------------------------------------------------
# Stage-2 — Hidden Risk model
# Trained only on Stage-1 low-risk accounts (rank > STAGE2_STAGE1_CUTOFF).
# Drops zero-variance features confirmed by statistical audit.
# ---------------------------------------------------------------------------
STAGE2_STAGE1_CUTOFF = 1000   # Stage-2 sees accounts Stage-1 ranked below this

STAGE2_MODEL_FEATURES = [
    f for f in EW_MODEL_FEATURES
    if f not in ("neft_fail_flag",)
]

STAGE2_REGISTRY_DIR = EW_REGISTRY_DIR / "stage2"
