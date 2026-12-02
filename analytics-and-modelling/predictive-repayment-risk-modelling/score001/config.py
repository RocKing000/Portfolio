"""
Feature registry, column maps, file paths, and runtime configuration.
All business-rule thresholds and file paths live here — not scattered in pipeline code.
"""

from pathlib import Path
from dataclasses import dataclass, field
from typing import Optional

# ---------------------------------------------------------------------------
# PATHS
# ---------------------------------------------------------------------------
REPO_ROOT  = Path(__file__).parent.parent
DATA_ROOT  = REPO_ROOT / "data" / "Demand"
NORMALIZED = DATA_ROOT / "normalized"
REGISTRY_DIR = REPO_ROOT / "score001" / "model_registry"

# ---------------------------------------------------------------------------
# DATA MANIFEST — maps YYYY-MM to actual file path
# Files are spread across M1-M6 and "latest files batch/M1-M6" subfolders.
# ---------------------------------------------------------------------------
DATA_MANIFEST: dict[str, Path] = {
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
    # September actuals are ground truth only — NEVER used as training features
    # "2026-09": DATA_ROOT / "compare" / "demand_2026_09.xlsb",
}

# ---------------------------------------------------------------------------
# COLUMN NORMALIZATION MAP
# Covers known variant spellings across Jan–Aug 2026 files.
# ---------------------------------------------------------------------------
COLUMN_MAP: dict[str, str] = {
    "ACCOUNT NO":         "account_no",
    "ACCT NAME":          "borrower_name",
    "Group ID":           "group_id",
    "INT_RATE":           "int_rate",
    "Int Rate":           "int_rate",          # Aug 2026
    "ACCT OPN DATE":      "acct_opn_date",
    "DISB_DATE":          "disb_date",
    "BALANCE":            "balance",
    "SANCT LIM":          "sanction_limit",
    "Demand":             "demand",
    "EMI Start Date":     "emi_start_date",
    "EMI End Date":       "emi_end_date",
    "PERIOD (In Months)": "period_months",
    "DPD":                "dpd",
    "Dpd":                "dpd",               # Apr 2026
    "Bank Bucket":        "bank_bucket",
    "Bucket":             "bucket",
    "NPA FLAG":           "npa_flag",
    "Collection Amount":  "collection_amount",
    "Deposit Status":     "deposit_status",
    "Branch":             "branch",
    "State":              "state",
    "RM Name":            "rm_name",
    "TM-NAME":            "tm_name",
    "TM Name":            "tm_name",
    "Arrear Amnt":        "arrear_amnt",
    "Scheduled-Date":     "scheduled_date",
    "NEFT Fail":          "neft_fail",
    "NEFT FAIL":          "neft_fail",
}

# ---------------------------------------------------------------------------
# CANONICAL COLUMN LIST (after normalization)
# ---------------------------------------------------------------------------
CANONICAL_COLS = [
    "account_no", "snapshot_month", "borrower_name", "group_id",
    "state", "branch", "rm_name", "tm_name",
    "int_rate", "acct_opn_date", "disb_date", "period_months",
    "emi_start_date", "emi_end_date",
    "balance", "sanction_limit", "demand", "collection_amount", "arrear_amnt",
    "dpd", "bucket", "bank_bucket", "npa_flag", "deposit_status",
    "scheduled_date", "neft_fail",
]

# ---------------------------------------------------------------------------
# FEATURE REGISTRY
# Each entry documents exactly what a feature is and when it is valid.
# This is the authoritative source for training/inference consistency.
# ---------------------------------------------------------------------------
@dataclass
class FeatureSpec:
    name: str
    description: str
    dtype: str                       # "numeric", "categorical", "binary", "date"
    source_col: str                  # canonical column or computed
    available_from: str              # "YYYY-MM" or "always"
    available_at_inference: bool
    missing_meaning: str             # what NaN means semantically
    required: bool                   # if True: missing → validation error
    allowed_min: Optional[float] = None
    allowed_max: Optional[float] = None
    default_policy: str = "block"    # "block" | "zero" | "mean" | "flag_missing"

FEATURE_REGISTRY: list[FeatureSpec] = [
    FeatureSpec("dpd", "Days Past Due at observation date", "numeric", "dpd",
                "always", True, "Should not be NaN for valid demand row",
                required=True, allowed_min=0, allowed_max=3650, default_policy="block"),
    FeatureSpec("balance", "Outstanding loan balance", "numeric", "balance",
                "always", True, "Missing if row was dropped before normalization",
                required=True, allowed_min=0, default_policy="block"),
    FeatureSpec("demand", "Scheduled repayment amount", "numeric", "demand",
                "always", True, "Must be >0 (rows with demand=0 excluded)",
                required=True, allowed_min=0.01, default_policy="block"),
    FeatureSpec("int_rate", "Interest rate (annual %)", "numeric", "int_rate",
                "always", True, "NaN if not reported", required=False,
                allowed_min=0, allowed_max=100, default_policy="mean"),
    FeatureSpec("period_months", "Loan tenure in months", "numeric", "period_months",
                "always", True, "NaN if disbursement date absent",
                required=False, allowed_min=1, allowed_max=360, default_policy="mean"),
    FeatureSpec("loan_age_days", "Days since disbursement at obs_date", "numeric", "computed",
                "always", True,
                "NaN when DISB_DATE absent (cannot compute); treated as unknown tenure",
                required=False, allowed_min=0, allowed_max=18250, default_policy="flag_missing"),
    FeatureSpec("payment_ratio", "collection_amount / demand at obs month", "numeric", "computed",
                "always", True, "0 when no collection recorded", required=False,
                allowed_min=0, allowed_max=1.0, default_policy="zero"),
    FeatureSpec("bucket_ord", "Ordinal DPD bucket (B0=0 … B4+=5)", "numeric", "computed",
                "always", True, "NaN if bucket label absent", required=False,
                allowed_min=0, allowed_max=5, default_policy="flag_missing"),
    FeatureSpec("group_max_dpd", "Max DPD among all members of the JLG group", "numeric", "computed",
                "always", True, "NaN for singleton groups", required=False,
                allowed_min=0, allowed_max=360, default_policy="flag_missing"),
    FeatureSpec("group_delinquency_rate", "Proportion of group members with dpd>0", "numeric", "computed",
                "always", True, "NaN if group has 0 members after demand filter",
                required=False, allowed_min=0, allowed_max=1, default_policy="flag_missing"),
    FeatureSpec("group_any_b2plus", "1 if any group member is in B2+ bucket", "binary", "computed",
                "always", True, "0 when group is unknown", required=False,
                allowed_min=0, allowed_max=1, default_policy="zero"),
    FeatureSpec("branch_overdue_rate", "Proportion of branch accounts with dpd>0", "numeric", "computed",
                "always", True, "NaN for unknown branch", required=False,
                allowed_min=0, allowed_max=1, default_policy="flag_missing"),
    FeatureSpec("branch_npa_rate", "Proportion of branch accounts flagged NPA", "numeric", "computed",
                "always", True, "NaN for unknown branch", required=False,
                allowed_min=0, allowed_max=1, default_policy="flag_missing"),
    FeatureSpec("rm_recovery_rate", "Proportion of RM's accounts with payment_ratio>=0.9", "numeric", "computed",
                "always", True, "NaN for unknown RM", required=False,
                allowed_min=0, allowed_max=1, default_policy="flag_missing"),
    FeatureSpec("rm_portfolio_dpd_rate", "Proportion of RM's accounts with dpd>0", "numeric", "computed",
                "always", True, "NaN for unknown RM", required=False,
                allowed_min=0, allowed_max=1, default_policy="flag_missing"),
    # arrear_amnt is INTENTIONALLY EXCLUDED from model features.
    # Reason: available only from Jun 2026 onwards; training observation is Jan 2026
    # where it is uniformly NaN/0. Including it would produce untrained weights
    # applied to real values at inference. See USGE audit: arrear_amnt leakage.
    # Re-evaluate when a training dataset with consistent arrear_amnt coverage exists.
    FeatureSpec("arrear_amnt", "[EXCLUDED FROM MODEL] Arrear amount", "numeric", "arrear_amnt",
                "2026-06", False,
                "NaN Jan-May 2026; real value Jun+ 2026. EXCLUDED from model features.",
                required=False, default_policy="flag_missing"),
    FeatureSpec("npa_flag_binary", "1 if NPA FLAG == Y", "binary", "computed",
                "always", True, "0 if not NPA", required=False,
                allowed_min=0, allowed_max=1, default_policy="zero"),
]

FEATURE_REGISTRY_MAP = {f.name: f for f in FEATURE_REGISTRY}

# Features used as model inputs (arrear_amnt explicitly excluded)
MODEL_FEATURES = [
    "dpd",
    "balance",
    "demand",
    "int_rate",
    "period_months",
    "loan_age_days",
    "payment_ratio",
    "bucket_ord",
    "group_max_dpd",
    "group_delinquency_rate",
    "group_any_b2plus",
    "branch_overdue_rate",
    "branch_npa_rate",
    "rm_recovery_rate",
    "rm_portfolio_dpd_rate",
    "npa_flag_binary",
    # missingness indicators for features with flag_missing policy
    "loan_age_days_missing",
    "bucket_ord_missing",
    "group_max_dpd_missing",
    "group_delinquency_rate_missing",
    "branch_overdue_rate_missing",
    "rm_recovery_rate_missing",
]

# ---------------------------------------------------------------------------
# BUCKET ORDERING
# ---------------------------------------------------------------------------
BUCKET_ORD = {"B0": 0, "B1": 1, "B2": 2, "B3": 3, "B4": 4, "B4+": 5}

# ---------------------------------------------------------------------------
# VALIDATION THRESHOLDS
# ---------------------------------------------------------------------------
VALIDATION_CONFIG = {
    # Proportion of null values in a required column that blocks the batch
    "max_null_rate_required":   0.0,
    # Proportion of null values in an optional column that triggers a warning
    "max_null_rate_warning":    0.20,
    # Minimum rows for a valid monthly file
    "min_rows_per_file":        10_000,
    # Maximum proportion of rows with impossible DPD (>3650 days)
    "max_impossible_dpd_rate":  0.001,
    # Maximum allowed group_max_dpd (outlier cap — 360 = 12 missed EMIs, beyond is data error)
    "dpd_outlier_cap":          360,
    # Maximum proportion of duplicate account_no rows
    "max_duplicate_rate":       0.01,
}

# ---------------------------------------------------------------------------
# PAYMENT STATUS (from Sep actuals)
# ---------------------------------------------------------------------------
PAID_VALUES    = {"1 EMI", "Excess Paid"}
PARTIAL_VALUES = {"Short Paid"}
# NaN = NOT_PAID (no collection recorded = did not pay)

# ---------------------------------------------------------------------------
# LABEL CONFIG
# ---------------------------------------------------------------------------
LABEL_CONFIG = {
    # SCORE-001: account recovered (dpd==0) at T+3 months
    "label_coll_horizon_months": 3,
    # SCORE-001 sustained: dpd==0 at T+3 AND T+4 AND T+5 (two extra months)
    "label_coll_sustained_extra_months": [4, 5],
    # SCORE-002 EW 3-month: any dpd>=30 in next 3 months
    "label_ew_3m_horizon": 3,
    "label_ew_3m_dpd_threshold": 30,
    # SCORE-002 EW 6-month: any dpd>=30 in next 6 months
    "label_ew_6m_horizon": 6,
    "label_ew_6m_dpd_threshold": 30,
}

# ---------------------------------------------------------------------------
# MONITORING THRESHOLDS
# ---------------------------------------------------------------------------
MONITORING_CONFIG = {
    # PSI >= 0.2 triggers model retraining review
    "psi_alert_threshold":       0.20,
    # PSI between 0.1 and 0.2 triggers a warning
    "psi_warning_threshold":     0.10,
    # Maximum allowed score distribution shift (KS statistic)
    "ks_drift_threshold":        0.10,
    # Minimum acceptable precision on live batch (if actuals available)
    "min_precision_alert":       0.85,
    # Maximum batch size (accounts)
    "max_batch_accounts":        300_000,
    # Minimum batch size (fewer than this is suspicious)
    "min_batch_accounts":        50_000,
}

# ---------------------------------------------------------------------------
# SAFEMODE CONFIG
# ---------------------------------------------------------------------------
SAFEMODE_CONFIG = {
    # If True, block output and raise SafeModeError on any critical validation failure
    "block_on_critical_failure": True,
    # If True, write a partial output with flags rather than blocking completely
    "allow_partial_output":      False,
    # Operator email/channel for alerts (placeholder — integrate with alerting system)
    "alert_recipient":           "ops@example.com",
}
