"""Unit tests for validation.py."""

import numpy as np
import pandas as pd
import pytest

from score001.validation import (
    SafeModeError,
    ValidationFinding,
    check_dpd_validity,
    check_duplicate_accounts,
    check_required_columns,
    check_row_count,
    validate_dataframe,
    assert_no_future_leakage,
)
from .conftest import make_snapshot


class TestCheckRequiredColumns:
    def test_passes_when_all_present(self):
        df = make_snapshot()
        findings = check_required_columns(df, ["account_no", "dpd", "demand"])
        assert not findings

    def test_critical_when_column_absent(self):
        df = make_snapshot().drop(columns=["dpd"])
        findings = check_required_columns(df, ["account_no", "dpd", "demand"])
        assert len(findings) == 1
        assert findings[0].severity == "CRITICAL"
        assert "dpd" in findings[0].detail


class TestCheckRowCount:
    def test_critical_on_empty(self):
        df = make_snapshot(n=100)   # below min_rows_per_file=10000
        findings = check_row_count(df)
        assert any(f.severity == "CRITICAL" for f in findings)

    def test_passes_on_normal_size(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=500)
        findings = check_row_count(df)
        assert not any(f.severity == "CRITICAL" for f in findings)


class TestCheckDuplicateAccounts:
    def test_critical_on_high_dup_rate(self):
        df = make_snapshot(n=100)
        # Stack all duplicates
        df_dup = pd.concat([df, df], ignore_index=True)
        findings = check_duplicate_accounts(df_dup)
        assert any(f.severity == "CRITICAL" for f in findings)

    def test_info_on_minor_dups(self):
        df = make_snapshot(n=200)
        # Duplicate just 1 row (0.5%)
        df_dup = pd.concat([df, df.iloc[:1]], ignore_index=True)
        findings = check_duplicate_accounts(df_dup)
        assert all(f.severity in ("INFO",) for f in findings)


class TestCheckDpdValidity:
    def test_critical_on_null_dpd(self):
        df = make_snapshot(n=100)
        df.loc[0:4, "dpd"] = np.nan
        findings = check_dpd_validity(df)
        assert any(f.check == "dpd_nulls_present" for f in findings)

    def test_critical_on_extreme_dpd(self):
        df = make_snapshot(n=100)
        df.loc[0, "dpd"] = 9999   # > 3650 cap and > 0.1% rate
        findings = check_dpd_validity(df)
        assert any("dpd_impossible" in f.check for f in findings)

    def test_no_silent_zero_fill(self):
        """DPD NaN must NOT be silently set to 0 by the validator."""
        df = make_snapshot(n=100)
        df.loc[0, "dpd"] = np.nan
        # Validator should flag it, not silently zero it
        findings = check_dpd_validity(df)
        assert any(f.check == "dpd_nulls_present" for f in findings)
        # The value should still be NaN (not 0)
        assert pd.isna(df.loc[0, "dpd"])


class TestValidateDataframe:
    def test_safe_mode_error_on_critical(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200).drop(columns=["dpd"])
        with pytest.raises(SafeModeError):
            validate_dataframe(df, snap_month="2026-01", block_on_critical=True)

    def test_no_raise_when_block_false(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200).drop(columns=["dpd"])
        # Should not raise
        findings = validate_dataframe(df, snap_month="2026-01", block_on_critical=False)
        assert any(f.severity == "CRITICAL" for f in findings)

    def test_clean_snap_passes(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200)
        findings = validate_dataframe(df, snap_month="2026-01", block_on_critical=True)
        assert not any(f.severity == "CRITICAL" for f in findings)


class TestTemporalLeakage:
    def test_blocks_same_month(self):
        df = make_snapshot()
        with pytest.raises(SafeModeError):
            assert_no_future_leakage(df, df, "2026-01", "2026-01")

    def test_blocks_outcome_before_obs(self):
        df = make_snapshot()
        with pytest.raises(SafeModeError):
            assert_no_future_leakage(df, df, "2026-03", "2026-01")

    def test_passes_correct_order(self):
        df = make_snapshot()
        assert_no_future_leakage(df, df, "2026-01", "2026-04")  # no exception
