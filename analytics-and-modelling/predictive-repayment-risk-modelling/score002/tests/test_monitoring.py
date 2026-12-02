"""
Synthetic-data tests for score002/monitoring.py. No real data needed.
"""
from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent))


def test_psi_detects_no_drift_on_identical_distributions():
    from score002.monitoring import compute_psi
    rng = np.random.default_rng(1)
    ref = pd.DataFrame({"payment_ratio": rng.uniform(0, 1, 2000), "pos_bucket": rng.integers(0, 4, 2000)})
    cur = pd.DataFrame({"payment_ratio": rng.uniform(0, 1, 2000), "pos_bucket": rng.integers(0, 4, 2000)})
    out = compute_psi(ref, cur, features=["payment_ratio", "pos_bucket"])
    assert (out["alert_level"] == "OK").all()


def test_psi_detects_real_drift():
    from score002.monitoring import compute_psi
    rng = np.random.default_rng(2)
    ref = pd.DataFrame({"payment_ratio": rng.uniform(0, 0.3, 2000)})
    cur = pd.DataFrame({"payment_ratio": rng.uniform(0.7, 1.0, 2000)})  # completely shifted
    out = compute_psi(ref, cur, features=["payment_ratio"])
    assert out.iloc[0]["alert_level"] == "ALERT"
    assert out.iloc[0]["psi"] >= 0.20


def test_psi_flags_missing_feature():
    from score002.monitoring import compute_psi
    ref = pd.DataFrame({"a": [1, 2, 3] * 10})
    cur = pd.DataFrame({"a": [1, 2, 3] * 10})
    out = compute_psi(ref, cur, features=["a", "not_a_real_feature"])
    assert out.set_index("feature").loc["not_a_real_feature", "alert_level"] == "MISSING"


def test_score_ks_drift_flags_shifted_scores():
    from score002.monitoring import score_ks_drift
    rng = np.random.default_rng(3)
    ref = rng.uniform(0, 0.2, 1000)
    shifted = rng.uniform(0.6, 1.0, 1000)
    same = rng.uniform(0, 0.2, 1000)
    assert score_ks_drift(ref, shifted)["alert"]
    assert not score_ks_drift(ref, same)["alert"]


def test_calibration_gap_detects_miscalibration():
    from score002.monitoring import calibration_gap

    class _FakeCalibrator:
        """Always predicts 0.1 regardless of input, a clearly wrong calibrator for this test."""
        def predict(self, x):
            return np.full(len(x), 0.1)

    rng = np.random.default_rng(4)
    scores = rng.uniform(0, 1, 500)
    y_true = (rng.uniform(size=500) < 0.9).astype(int)  # real rate 90%, calibrator says 10% everywhere
    out = calibration_gap(_FakeCalibrator(), scores, y_true)
    assert out["alert"] is True
    assert out["max_gap"] > 0.10


def test_retrain_decision_priority():
    from score002.monitoring import retrain_decision
    # calibration alert wins over everything else
    assert retrain_decision(psi_n_alert=0, ks_alert=False, calibration_alert=True) == "rollback"
    assert retrain_decision(psi_n_alert=2, ks_alert=False, calibration_alert=True) == "rollback"
    # drift without calibration alert -> retrain
    assert retrain_decision(psi_n_alert=1, ks_alert=False, calibration_alert=False) == "retrain"
    assert retrain_decision(psi_n_alert=0, ks_alert=True, calibration_alert=False) == "retrain"
    # 3 consecutive months of declining High-band precision -> retrain
    assert retrain_decision(0, False, False, band_precision_trend=[0.95, 0.90, 0.85, 0.80]) == "retrain"
    # non-monotonic decline does not trigger
    assert retrain_decision(0, False, False, band_precision_trend=[0.80, 0.95, 0.85, 0.90]) == "ok"
    # clean signals -> ok
    assert retrain_decision(0, False, False) == "ok"


def test_run_monitoring_overall_status():
    from score002.monitoring import run_monitoring
    rng = np.random.default_rng(5)
    ref_df = pd.DataFrame({"payment_ratio": rng.uniform(0, 1, 1000)})
    cur_df = pd.DataFrame({"payment_ratio": rng.uniform(0, 1, 1000)})
    cur_scores = rng.uniform(0, 1, 1000)
    report = run_monitoring(ref_df, cur_df, cur_scores, reference_scores=rng.uniform(0, 1, 1000), batch_month="2026-08")
    assert report.overall_status in {"OK", "WARNING", "ALERT"}
    assert report.n_accounts == 1000


if __name__ == "__main__":
    fails = 0
    for name, fn in sorted(globals().items()):
        if name.startswith("test_") and callable(fn):
            try:
                fn()
                print(f"PASS {name}", flush=True)
            except Exception as e:
                fails += 1
                print(f"FAIL {name}: {repr(e)[:400]}", flush=True)
    print("ALL PASS" if not fails else f"{fails} FAILED")
    sys.exit(1 if fails else 0)
