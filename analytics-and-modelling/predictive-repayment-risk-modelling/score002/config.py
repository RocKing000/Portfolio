"""Early Warning Detection"""

from __future__ import annotations

import os
from pathlib import Path

DATA_ROOT = Path(os.environ.get("SCORE002_DATA_ROOT", "./data/demand"))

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

EW_TRAIN_PAIRS = [
    ("2025-10", "2025-11"),
    ("2025-11", "2025-12"),
    ("2025-12", "2026-01"),
    ("2026-01", "2026-02"),
    ("2026-02", "2026-03"),
    ("2026-03", "2026-04"),
    ("2026-04", "2026-05"),
    ("2026-05", "2026-06"),
    ("2026-06", "2026-07"),
]
EW_TRAIN_PAIRS_V19 = EW_TRAIN_PAIRS

TRAIN_FLOOR_OBS      = "2026-01"
AS_OF_LABEL_MONTH    = "2026-07"
TRAIN_WINDOW_MONTHS  = 6
LEAN_TIERS = dict(high=1000, medium=2500)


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


EW_VAL_PAIR    = ("2026-06", "2026-07")
EW_TEST_PAIR   = ("2026-07", "2026-08")
EW_SCORE_MONTH = "2026-08"

_EW_FEATURES_FULL_57 = [
    "balance",
    "period_months",
    "loan_age_days",
    "remaining_tenure_days",
    "payment_ratio",
    "no_payment_flag",
    "neft_fail_flag",
    "no_payment_flag_lag1",
    "no_payment_flag_lag2",
    "no_payment_flag_lag3",
    "payment_trend",
    "consecutive_nonpay",
    "positive_pay_streak",
    "payment_regime",
    "regime_change_flag",
    "regime_duration",
    "group_size",
    "group_delinquency_rate",
    "group_max_dpd",
    "group_any_b2plus",
    "pos_bucket",
    "pos_dpd",
    "branch_overdue_rate",
    "rm_recovery_rate",
    "rm_portfolio_dpd_rate",
    "rm_portfolio_dpd_rate_delta",
    "state",
    "branch",
    "pos_bucket_x_no_payment",
    "streak_x_loan_age",
    "pos_bucket_delta",
    "pos_bucket_x_payment_ratio",
    "branch_relative_payment_ratio",
    "group_delinquency_rate_delta",
    "branch_overdue_rate_delta",
    "lifecycle_stage",
    "payment_ratio_deviation",
    "no_payment_deviation",
    "payment_ratio_x_group_delinquency",
    "payment_ratio_x_branch_relative",
    "group_delinquency_x_branch_relative",
    "rm_dpd_x_branch_relative",
    "streak_x_group_delinquency",
    "branch_overdue_x_rm_recovery",
    "customer_age",
    "occupation_risk_group",
    "no_payment_flag_lag4",
    "no_payment_flag_lag5",
    "group_payment_ratio_std",
    "group_payment_ratio_min",
    "group_peer_rank",
    "branch_nongroup_delinquency_rate",
    "payment_ratio_6m",
    "group_delinquency_rate_delta2",
    "payment_volatility_3m",
    "payment_ratio_vs_6m",
    "excess_payment_proxy",
]

EW_MODEL_FEATURES_V19 = list(_EW_FEATURES_FULL_57)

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
EW_FEATURES_REMOVED_R1 = [
    "lifecycle_stage", "streak_x_loan_age", "group_max_dpd", "group_delinquency_x_branch_relative",
    "payment_ratio_x_group_delinquency", "streak_x_group_delinquency", "payment_ratio_x_branch_relative",
    "rm_recovery_rate", "pos_bucket_delta", "pos_bucket_x_no_payment", "no_payment_deviation",
    "group_payment_ratio_std", "consecutive_nonpay",
    "customer_age", "occupation_risk_group",
    "no_payment_flag_lag3", "no_payment_flag_lag4", "no_payment_flag_lag5",
]
EW_FEATURES_REMOVED_ALL = EW_FEATURES_REMOVED + EW_FEATURES_REMOVED_R1
EW_MODEL_FEATURES = [f for f in _EW_FEATURES_FULL_57 if f not in EW_FEATURES_REMOVED_ALL]

EW_POS_FEATURE_COLS = [
    "pos_bucket", "pos_dpd",
    "pos_bucket_delta", "pos_bucket_x_no_payment", "pos_bucket_x_payment_ratio",
    "pos_bucket_lag1",
]

EW_BEHAVIORAL_FEATURE_COLS = [
    "no_payment_flag", "no_payment_flag_lag1", "no_payment_flag_lag2", "no_payment_flag_lag3",
    "payment_ratio", "payment_ratio_lag1",
    "payment_trend",
    "consecutive_nonpay", "positive_pay_streak",
    "neft_fail_flag",
    "streak_x_loan_age",
    "branch_relative_payment_ratio",
    "pos_bucket_x_no_payment",
    "payment_regime",
    "regime_change_flag",
    "regime_duration",
]

EW_SHOCK_MODE_FEATURES = [
    f for f in EW_MODEL_FEATURES
    if f not in EW_BEHAVIORAL_FEATURE_COLS
]

EW_LABEL_COL = "label_ew_not_paid"

EW_PSI_ALERT   = 0.20
EW_PSI_WARNING = 0.10

EW_REGISTRY_DIR = Path(os.environ.get("SCORE002_REGISTRY_DIR", str(Path(__file__).parent / "model_registry")))

STAGE2_STAGE1_CUTOFF = 1000

STAGE2_MODEL_FEATURES = [
    f for f in EW_MODEL_FEATURES
    if f not in ("neft_fail_flag",)
]

STAGE2_REGISTRY_DIR = EW_REGISTRY_DIR / "stage2"
