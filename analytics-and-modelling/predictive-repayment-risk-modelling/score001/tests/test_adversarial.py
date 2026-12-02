"""
Adversarial tests: corrupted files, missing columns, extreme values.

These test the pipeline's safe failure behavior — it should BLOCK on critical
failures rather than producing silently wrong output.
"""

import numpy as np
import pandas as pd
import pytest

from score001.validation import SafeModeError, validate_dataframe
from score001.features import run_feature_engineering, add_group_features, GROUP_DPD_CAP
from score001.constraints import PolicyEngine, ActionType
from .conftest import make_snapshot


OBS_DATE = pd.Timestamp("2026-01-31")


class TestMissingDPDColumn:
    """Pipeline must block when DPD column is absent — cannot score without it."""

    def test_feature_pipeline_without_dpd_column_blocked(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200).drop(columns=["dpd"])
        with pytest.raises(SafeModeError):
            run_feature_engineering(df, OBS_DATE, snap_month="2026-01",
                                    validate=True, block_on_critical=True)

    def test_validate_scores_without_dpd_is_critical(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200).drop(columns=["dpd"])
        findings = validate_dataframe(df, snap_month="2026-01", block_on_critical=False)
        assert any(f.severity == "CRITICAL" for f in findings)


class TestAllZeroDPD:
    """All DPD = 0 means no delinquent accounts — collection list should be empty."""

    def test_all_dpd_zero_no_false_positives(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200)
        df["dpd"] = 0
        df["bucket"] = "B0"
        out = run_feature_engineering(df, OBS_DATE, snap_month="2026-01",
                                      validate=True, block_on_critical=True)
        # group_max_dpd should be 0 for all groups
        assert (out["group_max_dpd"] == 0).all()
        # group_any_b2plus should be 0
        assert (out["group_any_b2plus"] == 0).all()


class TestExtremeDPDValues:
    """DPD > GROUP_DPD_CAP must not contaminate all group members."""

    def test_single_corrupted_dpd_does_not_poison_group(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200)
        # Corrupt one record with impossible DPD
        group = df["group_id"].iloc[5]
        df.loc[df["group_id"] == group, "dpd"] = 9999
        out = run_feature_engineering(df, OBS_DATE, snap_month="2026-01",
                                      validate=False)
        # group_max_dpd should be capped at GROUP_DPD_CAP
        group_rows = out[out["group_id"] == group]
        assert group_rows["group_max_dpd"].max() <= GROUP_DPD_CAP


class TestDuplicateAccounts:
    """Duplicate accounts must be deduplicated before scoring."""

    def test_dedup_removes_extra_rows(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200)
        df_dup = pd.concat([df, df.iloc[:50]], ignore_index=True)
        out = run_feature_engineering(df_dup, OBS_DATE, snap_month="2026-01",
                                      validate=False)
        assert out["account_no"].duplicated().sum() == 0


class TestCorruptedFile:
    """File with all-null demand is invalid and should be blocked."""

    def test_all_null_demand_blocked(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200)
        df["demand"] = np.nan
        # After filtering demand > 0, no rows remain → row count critical
        with pytest.raises((SafeModeError, ValueError)):
            run_feature_engineering(df, OBS_DATE, snap_month="2026-01",
                                    validate=True, block_on_critical=True)


class TestNPAConstraint:
    """NPA accounts must be hard-blocked from standard collections by the policy layer."""

    def test_npa_accounts_blocked(self):
        engine = PolicyEngine()
        row = {
            "account_no": "NPA001",
            "npa_flag":   "Y",
            "dpd":        120.0,
            "balance":    50000,
        }
        result = engine.evaluate_row(row)
        assert not result.eligible
        assert result.action == ActionType.EXCLUDED_COMPLIANCE
        assert result.reason_code == "NPA_SARFAESI_REQUIRED"

    def test_npa_flag_case_insensitive(self):
        engine = PolicyEngine()
        for flag in ["Y", "y", " Y ", " y "]:
            row = {"account_no": "A001", "npa_flag": flag, "dpd": 30.0, "balance": 5000}
            result = engine.evaluate_row(row)
            assert not result.eligible


class TestNullDPDConstraint:
    """Null DPD must route to manual review — not silently score as zero."""

    def test_null_dpd_routes_to_manual_review(self):
        engine = PolicyEngine()
        row = {
            "account_no": "A001",
            "npa_flag":   "N",
            "dpd":        np.nan,
            "balance":    10000,
        }
        result = engine.evaluate_row(row)
        assert result.action == ActionType.MANUAL_REVIEW
        assert result.reason_code == "UNKNOWN_DPD"


class TestExtremeDPDConstraint:
    """DPD > 720 days must be blocked for legal review."""

    def test_extreme_dpd_blocked(self):
        engine = PolicyEngine()
        row = {
            "account_no": "A001",
            "npa_flag":   "N",
            "dpd":        900.0,
            "balance":    10000,
        }
        result = engine.evaluate_row(row)
        assert not result.eligible
        assert result.reason_code == "EXTREME_DPD_LEGAL_REVIEW"


class TestArrearAmntExclusion:
    """arrear_amnt must never appear in MODEL_FEATURES."""

    def test_arrear_amnt_not_in_model_features(self):
        from score001.config import MODEL_FEATURES
        assert "arrear_amnt" not in MODEL_FEATURES, \
            "arrear_amnt was added to MODEL_FEATURES — this is a P0 violation. " \
            "It is uniformly NaN at training time (Jan 2026)."


class TestTemporalLeakagePrevention:
    """Outcome months must never precede or equal the observation month."""

    def test_future_leakage_blocked(self):
        from score001.validation import assert_no_future_leakage
        df = make_snapshot(n=100)
        with pytest.raises(SafeModeError):
            assert_no_future_leakage(df, df, obs_month="2026-04", outcome_month="2026-01")

    def test_same_month_blocked(self):
        from score001.validation import assert_no_future_leakage
        df = make_snapshot(n=100)
        with pytest.raises(SafeModeError):
            assert_no_future_leakage(df, df, obs_month="2026-01", outcome_month="2026-01")
