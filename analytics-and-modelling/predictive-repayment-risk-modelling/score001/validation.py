"""
P0: Input schema validation and missing-data policy enforcement.

Every batch of input data passes through validate_dataframe() before any
feature engineering or model scoring happens. Failures either block the batch
(SafeMode) or log a warning, depending on severity.
"""

from __future__ import annotations
import warnings
from dataclasses import dataclass, field
from typing import Any

import numpy as np
import pandas as pd

from .config import VALIDATION_CONFIG, FEATURE_REGISTRY_MAP, MONITORING_CONFIG


# ---------------------------------------------------------------------------
# SafeMode exception
# ---------------------------------------------------------------------------
class SafeModeError(Exception):
    """Raised when a critical validation failure blocks the pipeline."""

    def __init__(self, message: str, findings: list[dict] | None = None):
        super().__init__(message)
        self.findings = findings or []


# ---------------------------------------------------------------------------
# Finding dataclass
# ---------------------------------------------------------------------------
@dataclass
class ValidationFinding:
    severity: str          # "CRITICAL" | "WARNING" | "INFO"
    check: str             # short name
    detail: str            # human-readable description
    affected_rows: int = 0
    affected_col: str = ""
    metric: Any = None

    def as_dict(self) -> dict:
        return {
            "severity":     self.severity,
            "check":        self.check,
            "detail":       self.detail,
            "affected_rows": self.affected_rows,
            "affected_col": self.affected_col,
            "metric":       self.metric,
        }


# ---------------------------------------------------------------------------
# Individual check functions
# ---------------------------------------------------------------------------

def check_required_columns(df: pd.DataFrame, required: list[str]) -> list[ValidationFinding]:
    findings = []
    missing = [c for c in required if c not in df.columns]
    if missing:
        findings.append(ValidationFinding(
            "CRITICAL", "missing_required_columns",
            f"Required columns absent: {missing}",
            affected_col=str(missing),
        ))
    return findings


def check_row_count(df: pd.DataFrame) -> list[ValidationFinding]:
    findings = []
    n = len(df)
    cfg = VALIDATION_CONFIG
    if n < cfg["min_rows_per_file"]:
        findings.append(ValidationFinding(
            "CRITICAL", "insufficient_rows",
            f"Only {n:,} rows — expected at least {cfg['min_rows_per_file']:,}. "
            "File may be truncated or empty.",
            affected_rows=n,
        ))
    elif n > MONITORING_CONFIG["max_batch_accounts"]:
        findings.append(ValidationFinding(
            "WARNING", "oversized_batch",
            f"{n:,} rows exceeds configured max {MONITORING_CONFIG['max_batch_accounts']:,}.",
            affected_rows=n,
        ))
    return findings


def check_duplicate_accounts(df: pd.DataFrame) -> list[ValidationFinding]:
    if "account_no" not in df.columns:
        return []
    dupes = df.duplicated("account_no").sum()
    rate  = dupes / len(df) if len(df) > 0 else 0
    if rate > VALIDATION_CONFIG["max_duplicate_rate"]:
        return [ValidationFinding(
            "CRITICAL", "duplicate_accounts",
            f"{dupes:,} duplicate account_no rows ({rate:.1%}) — exceeds threshold "
            f"{VALIDATION_CONFIG['max_duplicate_rate']:.1%}.",
            affected_rows=int(dupes),
            affected_col="account_no",
            metric=rate,
        )]
    elif dupes > 0:
        return [ValidationFinding(
            "INFO", "duplicate_accounts_minor",
            f"{dupes:,} duplicate account_no rows ({rate:.1%}) — within threshold.",
            affected_rows=int(dupes),
            affected_col="account_no",
        )]
    return []


def check_dpd_validity(df: pd.DataFrame) -> list[ValidationFinding]:
    findings = []
    if "dpd" not in df.columns:
        return findings
    dpd = pd.to_numeric(df["dpd"], errors="coerce")
    null_count = dpd.isna().sum()
    if null_count > 0:
        # DPD must not silently become zero
        findings.append(ValidationFinding(
            "CRITICAL", "dpd_nulls_present",
            f"{null_count:,} rows have null DPD after numeric conversion. "
            "These will NOT be silently set to zero — check source data.",
            affected_rows=int(null_count),
            affected_col="dpd",
        ))
    cap = VALIDATION_CONFIG["dpd_outlier_cap"]
    over_cap = (dpd > cap).sum()
    if over_cap > 0:
        rate = over_cap / len(df)
        sev = "CRITICAL" if rate > VALIDATION_CONFIG["max_impossible_dpd_rate"] else "WARNING"
        findings.append(ValidationFinding(
            sev, "dpd_impossible_values",
            f"{over_cap:,} rows ({rate:.2%}) have DPD > {cap} (> 10 years). "
            "Likely data entry errors.",
            affected_rows=int(over_cap),
            affected_col="dpd",
            metric=over_cap,
        ))
    negative = (dpd < 0).sum()
    if negative > 0:
        findings.append(ValidationFinding(
            "CRITICAL", "dpd_negative",
            f"{negative:,} rows have DPD < 0. Invalid.",
            affected_rows=int(negative),
            affected_col="dpd",
        ))
    return findings


def check_null_rates(df: pd.DataFrame) -> list[ValidationFinding]:
    findings = []
    for col in df.select_dtypes(include=[np.number, object]).columns:
        null_rate = df[col].isna().mean()
        spec = FEATURE_REGISTRY_MAP.get(col)
        if spec and spec.required and null_rate > VALIDATION_CONFIG["max_null_rate_required"]:
            findings.append(ValidationFinding(
                "CRITICAL", "required_column_has_nulls",
                f"Column '{col}' is required but has {null_rate:.1%} null rate.",
                affected_rows=int(df[col].isna().sum()),
                affected_col=col,
                metric=null_rate,
            ))
        elif null_rate > VALIDATION_CONFIG["max_null_rate_warning"]:
            findings.append(ValidationFinding(
                "WARNING", "high_null_rate",
                f"Column '{col}' has {null_rate:.1%} null rate (threshold: "
                f"{VALIDATION_CONFIG['max_null_rate_warning']:.0%}).",
                affected_rows=int(df[col].isna().sum()),
                affected_col=col,
                metric=null_rate,
            ))
    return findings


def check_demand_positivity(df: pd.DataFrame) -> list[ValidationFinding]:
    if "demand" not in df.columns:
        return []
    bad = (pd.to_numeric(df["demand"], errors="coerce") <= 0).sum()
    null = df["demand"].isna().sum()
    findings = []
    if null > 0:
        findings.append(ValidationFinding(
            "CRITICAL", "demand_null",
            f"{null:,} rows have null demand. These will be excluded.",
            affected_rows=int(null), affected_col="demand",
        ))
    if bad > 0:
        findings.append(ValidationFinding(
            "WARNING", "demand_non_positive",
            f"{bad:,} rows have demand <= 0. These will be excluded.",
            affected_rows=int(bad), affected_col="demand",
        ))
    return findings


def check_account_id_format(df: pd.DataFrame) -> list[ValidationFinding]:
    if "account_no" not in df.columns:
        return []
    null_ids = df["account_no"].isna().sum()
    empty_ids = (df["account_no"].astype(str).str.strip() == "").sum()
    findings = []
    if null_ids > 0:
        findings.append(ValidationFinding(
            "CRITICAL", "null_account_ids",
            f"{null_ids:,} rows have null account_no.",
            affected_rows=int(null_ids), affected_col="account_no",
        ))
    if empty_ids > 0:
        findings.append(ValidationFinding(
            "CRITICAL", "empty_account_ids",
            f"{empty_ids:,} rows have empty account_no.",
            affected_rows=int(empty_ids), affected_col="account_no",
        ))
    return findings


def check_disb_date_coverage(df: pd.DataFrame) -> list[ValidationFinding]:
    if "disb_date" not in df.columns:
        return []
    null_rate = df["disb_date"].isna().mean()
    if null_rate > 0:
        return [ValidationFinding(
            "INFO" if null_rate < 0.05 else "WARNING",
            "disb_date_nulls",
            f"DISB_DATE null for {null_rate:.1%} of accounts — loan_age_days will be NaN for these. "
            "This is expected in some monthly files.",
            affected_rows=int(df["disb_date"].isna().sum()),
            affected_col="disb_date",
            metric=null_rate,
        )]
    return []


def check_arrear_amnt_availability(df: pd.DataFrame, snap_month: str) -> list[ValidationFinding]:
    """Warn if arrear_amnt is being used in a period when it was not available."""
    if "arrear_amnt" not in df.columns:
        return []
    # arrear_amnt available from Jun 2026 onwards
    from datetime import datetime
    try:
        month_dt = datetime.strptime(snap_month, "%Y-%m")
    except (ValueError, TypeError):
        return []
    available_from = datetime(2026, 6, 1)
    if month_dt < available_from:
        non_null = df["arrear_amnt"].notna().sum()
        if non_null > 0:
            return [ValidationFinding(
                "WARNING", "arrear_amnt_unexpected_data",
                f"arrear_amnt has {non_null:,} non-null values in {snap_month}, "
                "but this field is only available from Jun 2026. Investigate data source.",
                affected_rows=int(non_null), affected_col="arrear_amnt",
            )]
        return [ValidationFinding(
            "INFO", "arrear_amnt_unavailable",
            f"arrear_amnt is uniformly NaN for {snap_month} as expected (available Jun 2026+). "
            "This feature is EXCLUDED from model inputs.",
            affected_col="arrear_amnt",
        )]
    return []


def check_column_name_variants(df: pd.DataFrame) -> list[ValidationFinding]:
    """Detect known column-name variants that were not caught by COLUMN_MAP."""
    known_variants = {
        "DPD": "dpd is normalized",
        "Dpd": "dpd Apr2026 variant — should already be mapped",
        "INT_RATE": "int_rate is normalized",
        "Int Rate": "int_rate Aug2026 variant — should already be mapped",
        "TM-NAME": "tm_name variant — should already be mapped",
    }
    findings = []
    for raw_col, note in known_variants.items():
        if raw_col in df.columns:
            findings.append(ValidationFinding(
                "WARNING", "unmapped_column_variant",
                f"Column '{raw_col}' found in dataframe — it should have been normalized. "
                f"Note: {note}. Run normalize_columns() before validation.",
                affected_col=raw_col,
            ))
    return findings


# ---------------------------------------------------------------------------
# Main entry point
# ---------------------------------------------------------------------------
REQUIRED_COLS_FOR_SCORING = ["account_no", "dpd", "demand", "balance"]
REQUIRED_COLS_FOR_TRAINING = REQUIRED_COLS_FOR_SCORING + ["deposit_status"]


def validate_dataframe(
    df: pd.DataFrame,
    snap_month: str = "",
    mode: str = "scoring",     # "scoring" | "training"
    block_on_critical: bool = True,
) -> list[ValidationFinding]:
    """
    Run all validation checks on a normalized dataframe.

    Parameters
    ----------
    df           : Normalized dataframe (after COLUMN_MAP applied).
    snap_month   : "YYYY-MM" snapshot month string (for arrear_amnt check).
    mode         : "scoring" or "training".
    block_on_critical : If True, raise SafeModeError on any CRITICAL finding.

    Returns
    -------
    List of ValidationFinding objects (all severities).
    Raises SafeModeError if block_on_critical and any CRITICAL found.
    """
    required = REQUIRED_COLS_FOR_TRAINING if mode == "training" else REQUIRED_COLS_FOR_SCORING

    findings: list[ValidationFinding] = []
    findings += check_required_columns(df, required)
    findings += check_row_count(df)
    findings += check_duplicate_accounts(df)
    findings += check_account_id_format(df)
    findings += check_dpd_validity(df)
    findings += check_demand_positivity(df)
    findings += check_null_rates(df)
    findings += check_disb_date_coverage(df)
    findings += check_arrear_amnt_availability(df, snap_month)
    findings += check_column_name_variants(df)

    # Print summary
    by_sev = {"CRITICAL": 0, "WARNING": 0, "INFO": 0}
    for f in findings:
        by_sev[f.severity] = by_sev.get(f.severity, 0) + 1

    if by_sev["CRITICAL"] > 0:
        print(f"  [VALIDATION] CRITICAL:{by_sev['CRITICAL']}  WARNING:{by_sev['WARNING']}  INFO:{by_sev['INFO']}")
        for f in findings:
            if f.severity == "CRITICAL":
                print(f"    [FAIL] {f.check}: {f.detail}")
        if block_on_critical:
            raise SafeModeError(
                f"Batch blocked: {by_sev['CRITICAL']} critical validation failure(s). "
                "Fix input data or check SafeMode configuration.",
                findings=[f.as_dict() for f in findings if f.severity == "CRITICAL"],
            )
    elif by_sev["WARNING"] > 0:
        print(f"  [VALIDATION] OK with WARNING:{by_sev['WARNING']}  INFO:{by_sev['INFO']}")
        for f in findings:
            if f.severity == "WARNING":
                print(f"    [WARN] {f.check}: {f.detail}")
    else:
        print(f"  [VALIDATION] OK  INFO:{by_sev['INFO']}")

    return findings


def assert_no_future_leakage(
    obs_df: pd.DataFrame,
    outcome_df: pd.DataFrame,
    obs_month: str,
    outcome_month: str,
) -> None:
    """
    Assert that outcome_df contains no features that could have been used
    as inputs at obs_month. Raises SafeModeError if the outcome month
    is not strictly after the observation month.
    """
    from datetime import datetime
    obs_dt     = datetime.strptime(obs_month,     "%Y-%m")
    outcome_dt = datetime.strptime(outcome_month, "%Y-%m")
    if outcome_dt <= obs_dt:
        raise SafeModeError(
            f"Temporal leakage detected: outcome month '{outcome_month}' is not "
            f"strictly after observation month '{obs_month}'.",
        )
    # Check that account_no overlap is expected (same portfolio)
    obs_accts     = set(obs_df["account_no"])
    outcome_accts = set(outcome_df["account_no"])
    only_in_outcome = outcome_accts - obs_accts
    if len(only_in_outcome) / max(len(outcome_accts), 1) > 0.50:
        warnings.warn(
            f"More than 50% of outcome accounts ({len(only_in_outcome):,}) are not in the "
            f"observation set. This may indicate a dataset join error.",
            UserWarning,
            stacklevel=2,
        )
