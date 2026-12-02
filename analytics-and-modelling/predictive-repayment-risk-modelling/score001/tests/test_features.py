"""Unit tests for features.py."""

import numpy as np
import pandas as pd
import pytest

from score001.features import (
    GROUP_DPD_CAP,
    add_derived_features,
    add_group_features,
    build_feature_matrix,
    normalize_columns,
    run_feature_engineering,
)
from score001.config import MODEL_FEATURES
from .conftest import make_snapshot


OBS_DATE = pd.Timestamp("2026-01-31")


class TestNormalizeColumns:
    def test_maps_raw_to_canonical(self):
        df = pd.DataFrame({
            "ACCOUNT NO": ["A001"],
            "DPD": [30],
            "BALANCE": [10000],
            "Demand": [500],
        })
        out = normalize_columns(df)
        assert "account_no" in out.columns
        assert "dpd" in out.columns
        assert "ACCOUNT NO" not in out.columns

    def test_account_no_stripped(self):
        df = pd.DataFrame({"ACCOUNT NO": ["  A001  "]})
        out = normalize_columns(df)
        assert out["account_no"].iloc[0] == "A001"


class TestDerivedFeatures:
    def test_payment_ratio_computed(self):
        df = make_snapshot(n=100)
        out = add_derived_features(df, OBS_DATE)
        assert "payment_ratio" in out.columns
        assert out["payment_ratio"].notna().any()

    def test_payment_ratio_capped_at_10(self):
        df = make_snapshot(n=100)
        df["collection_amount"] = df["demand"] * 15   # extreme excess
        out = add_derived_features(df, OBS_DATE)
        assert out["payment_ratio"].max() <= 10

    def test_dpd_not_silently_zeroed(self):
        df = make_snapshot(n=100)
        df.loc[0, "dpd"] = np.nan
        out = add_derived_features(df, OBS_DATE)
        assert pd.isna(out.loc[0, "dpd"]), "NaN DPD must NOT be silently set to 0"

    def test_bucket_ord_missing_flag(self):
        df = make_snapshot(n=100)
        df.loc[0, "bucket"] = np.nan
        out = add_derived_features(df, OBS_DATE)
        assert out.loc[0, "bucket_ord_missing"] == 1

    def test_loan_age_days_missing_flag(self):
        df = make_snapshot(n=100)
        df.loc[0, "disb_date"] = np.nan
        out = add_derived_features(df, OBS_DATE)
        assert out.loc[0, "loan_age_days_missing"] == 1


class TestGroupFeatures:
    def test_group_delinquency_rate_zero_for_all_current(self):
        df = make_snapshot(n=100)
        df["dpd"] = 0
        out = add_group_features(df)
        assert (out["group_delinquency_rate"] == 0).all()

    def test_group_max_dpd_outlier_capped(self):
        df = make_snapshot(n=10)
        df.loc[0, "dpd"] = 9999
        out = add_group_features(df)
        assert out["group_max_dpd"].max() <= GROUP_DPD_CAP

    def test_singleton_group_gets_missing_flag(self):
        df = make_snapshot(n=10)
        df.loc[0, "group_id"] = "SINGLETON_UNIQUE"
        out = add_group_features(df)
        flag = out[out["group_id"] == "SINGLETON_UNIQUE"]["group_delinquency_rate_missing"]
        assert flag.iloc[0] == 1

    def test_group_any_b2plus_correct(self):
        df = make_snapshot(n=10)
        group = df["group_id"].iloc[0]
        # Set all members of this group to DPD=90 (B3, > 31)
        df.loc[df["group_id"] == group, "dpd"] = 90
        out = add_group_features(df)
        assert out[out["group_id"] == group]["group_any_b2plus"].iloc[0] == 1


class TestBuildFeatureMatrix:
    def test_all_model_features_present(self):
        df = make_snapshot(n=100)
        df = add_derived_features(df, OBS_DATE)
        df = add_group_features(df)
        from score001.features import add_branch_features, add_rm_features
        df = add_branch_features(df)
        df = add_rm_features(df)
        matrix = build_feature_matrix(df)
        for feat in MODEL_FEATURES:
            assert feat in matrix.columns, f"Missing feature: {feat}"

    def test_arrear_amnt_not_in_model_features(self):
        assert "arrear_amnt" not in MODEL_FEATURES

    def test_nan_preserved_for_hgbc(self):
        df = make_snapshot(n=100, include_nulls=True)
        df = add_derived_features(df, OBS_DATE)
        df = add_group_features(df)
        from score001.features import add_branch_features, add_rm_features
        df = add_branch_features(df)
        df = add_rm_features(df)
        matrix = build_feature_matrix(df)
        # Verify NaN values are left for HGBC (not filled to 0 for non-indicator features)
        assert matrix["dpd"].isna().any()


class TestRunFeatureEngineering:
    def test_full_pipeline_runs(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=300)
        out = run_feature_engineering(df, OBS_DATE, snap_month="2026-01",
                                      validate=True, block_on_critical=True)
        assert len(out) > 0
        assert "group_delinquency_rate" in out.columns

    def test_deduplication_keeps_last(self, monkeypatch):
        import score001.validation as v
        monkeypatch.setitem(v.VALIDATION_CONFIG, "min_rows_per_file", 100)
        df = make_snapshot(n=200)
        # Duplicate row 0 with different balance
        dup = df.iloc[[0]].copy()
        dup["balance"] = 999999
        df = pd.concat([df, dup], ignore_index=True)
        out = run_feature_engineering(df, OBS_DATE, snap_month="2026-01",
                                      validate=False)
        acct = df["account_no"].iloc[0]
        assert out[out["account_no"] == acct]["balance"].iloc[0] == 999999
