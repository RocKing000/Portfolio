"""
Synthetic-data test suite for the modules that need no real production data and no
score001 dependency: model.py, labels.py, filters.py, if_layer.py, logic_gate.py,
contagion_layer.py, archetype_layers.py.

Run directly (py tests/test_core.py from the score002/ parent directory) or with pytest.
No account numbers, client data, or real file paths are used anywhere in this file.
"""
from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent.parent.parent))


# ---------------------------------------------------------------------------
# model.py: threshold_tiers, rank_tiers, train
# ---------------------------------------------------------------------------

def test_threshold_tiers_band_boundaries():
    from score002.model import threshold_tiers
    p = np.array([0.0, 0.49, 0.50, 0.79, 0.80, 1.0])
    t = threshold_tiers(p, high=0.80, medium=0.50)
    assert list(t) == ["Low Risk", "Low Risk", "Medium Risk", "Medium Risk", "High Risk", "High Risk"]


def test_threshold_tiers_no_low_band_when_medium_is_none():
    from score002.model import threshold_tiers
    p = np.array([0.0, 0.3, 0.79, 0.80, 1.0])
    t = threshold_tiers(p, high=0.80, medium=None)
    assert list(t) == ["Medium Risk", "Medium Risk", "Medium Risk", "High Risk", "High Risk"]
    assert "Low Risk" not in t


def test_rank_tiers_exact_counts_and_ties():
    from score002.model import rank_tiers
    rng = np.random.default_rng(5)
    s = rng.uniform(size=6000)
    t = rank_tiers(s, 1000, 2500)
    assert (t == "High Risk").sum() == 1000
    assert (t == "Medium Risk").sum() == 2500
    assert (t == "Low Risk").sum() == 2500
    order = np.argsort(-s)
    assert set(t[order[:1000]]) == {"High Risk"}
    ties = rank_tiers(np.zeros(10), 2, 3)
    assert (ties == "High Risk").sum() == 2 and (ties == "Medium Risk").sum() == 3
    assert (rank_tiers(s[:5], 10, 10) != "Low Risk").all()  # tier sizes larger than the list are safe


def _synthetic_training_frame(n_per_month=1200, months=("2026-01", "2026-02", "2026-03"), seed=3):
    rng = np.random.default_rng(seed)
    parts = []
    for m in months:
        pr = rng.uniform(0, 1.2, n_per_month)
        pos = (rng.uniform(size=n_per_month) < (0.03 + 0.4 * (pr < 0.3))).astype(int)
        parts.append(pd.DataFrame({
            "account_no": [f"{m}-{i}" for i in range(n_per_month)],
            "obs_month": m,
            "payment_ratio": pr,
            "pos_bucket": rng.integers(0, 3, n_per_month),
            "branch": rng.choice(["a", "b", "c"], n_per_month),
            "label_ew_not_paid": pos,
        }))
    return pd.concat(parts, ignore_index=True)


def test_train_raw_vs_calibrated_paths():
    from score002.model import train, RawScorePipeline, IsotonicCalibratedPipeline
    d = _synthetic_training_frame()
    feats = ["payment_ratio", "pos_bucket", "branch"]
    kw = dict(train_df=d, val_df=d.tail(300), test_df=d.tail(300), features=feats,
              hgbc_params=dict(max_iter=25, random_state=1), temporal_decay=1.0)

    raw, art = train(calibrate=False, **kw)
    assert isinstance(raw, RawScorePipeline) and not hasattr(raw, "isotonic")
    assert art.score_type == "raw" and art.n_train == len(d)  # every training row fitted, nothing held out
    X = d[feats].head(200)
    assert np.allclose(raw.predict_proba(X), raw.base_pipeline.predict_proba(X))

    cal, cart = train(calibrate=True, use_recent_month_cal=True, **kw)
    assert isinstance(cal, IsotonicCalibratedPipeline) and cart.score_type == "calibrated"
    p = cal.predict_proba(X)[:, 1]
    assert p.min() >= 0 and p.max() <= 1 and np.isfinite(p).all()


def test_train_fitting_ignores_val_and_test_frames():
    """Data cutoff firewall: the raw model must not change when only val_df/test_df change."""
    from score002.model import train
    d = _synthetic_training_frame()
    feats = ["payment_ratio", "pos_bucket", "branch"]
    base = dict(train_df=d, features=feats, hgbc_params=dict(max_iter=25, random_state=1),
                temporal_decay=1.0, calibrate=False)
    rng = np.random.default_rng(5)
    later = d.tail(300).copy()
    later_changed = later.copy()
    later_changed["label_ew_not_paid"] = rng.integers(0, 2, len(later))
    later_changed["payment_ratio"] = rng.random(len(later))
    m1, _ = train(val_df=later, test_df=later, **base)
    m2, _ = train(val_df=later_changed, test_df=later_changed, **base)
    X = d[feats].head(200)
    assert np.array_equal(m1.predict_proba(X), m2.predict_proba(X))


# ---------------------------------------------------------------------------
# labels.py: build_label_ew
# ---------------------------------------------------------------------------

def test_build_label_ew_paid_short_paid_blank_and_missing():
    from score002.labels import build_label_ew
    obs = pd.DataFrame({"account_no": ["1", "2", "3", "4", "5"]})
    nxt = pd.DataFrame({
        "account_no": ["1", "2", "3", "4"],  # account "5" absent from next month -> dropped
        "deposit_status": ["1 EMI", "Excess Paid", "Short Paid", np.nan],
    })
    out = build_label_ew(obs, nxt)
    assert len(out) == 4  # account 5 dropped, unknown outcome
    lab = out.set_index("account_no")["label_ew_not_paid"]
    assert lab["1"] == 0 and lab["2"] == 0  # paid statuses
    assert lab["3"] == 1  # short paid = not paid
    assert lab["4"] == 1  # blank/NaN = not paid

    # the 3-way breakdown explains *why* each positive label fired, without
    # changing label_ew_not_paid itself
    cat = out.set_index("account_no")["label_outcome_category"]
    assert cat["1"] == "paid" and cat["2"] == "paid"
    assert cat["3"] == "explicit_short_paid"
    assert cat["4"] == "blank_missing"


def test_outcome_category_flags_unexpected_vocabulary():
    from score002.labels import build_label_ew
    obs = pd.DataFrame({"account_no": ["1"]})
    nxt = pd.DataFrame({"account_no": ["1"], "deposit_status": ["Some New Status"]})
    import warnings
    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        out = build_label_ew(obs, nxt)
    assert out.iloc[0]["label_ew_not_paid"] == 1  # still counted as not-paid
    assert out.iloc[0]["label_outcome_category"] == "other_unexpected"


# ---------------------------------------------------------------------------
# filters.py: pre_screen_gate, apply_filters
# ---------------------------------------------------------------------------

def test_pre_screen_gate_one_failing_condition_disqualifies():
    from score002.filters import pre_screen_gate
    safe_row = {
        "no_payment_flag": 0, "no_payment_flag_lag1": 0, "no_payment_flag_lag2": 0,
        "consecutive_nonpay": 0, "payment_ratio": 1.0, "neft_fail_flag": 0,
        "regime_change_flag": 0, "pos_bucket": 0, "pos_bucket_delta": 0,
        "no_payment_flag_lag3": 0, "group_delinquency_rate": 0.0,
        "group_delinquency_rate_delta": 0.0, "group_any_b2plus": 0,
        "positive_pay_streak": 4, "payment_ratio_6m": 0.95,
    }
    bad_row = dict(safe_row); bad_row["no_payment_flag"] = 1  # one condition fails
    df = pd.DataFrame([safe_row, bad_row])
    safe = pre_screen_gate(df)
    assert safe.iloc[0] == True and safe.iloc[1] == False


def test_apply_filters_precedence_hard_up_wins_over_hard_down():
    from score002.filters import apply_filters
    df = pd.DataFrame([{
        "risk_band": "Medium Risk",
        "no_payment_flag": 1, "payment_ratio": 0.0,  # triggers zero_payment (hard_up)
        "positive_pay_streak": 5, "excess_payment_proxy": 1,  # would also trigger consistent_strong_payer (hard_down)
    }])
    band, applied = apply_filters(df, band_col="risk_band")
    assert band.iloc[0] == "High Risk"  # hard_up beats hard_down
    assert applied.iloc[0] == "zero_payment"


# ---------------------------------------------------------------------------
# if_layer.py: regression test for the normalization-scale bug
# ---------------------------------------------------------------------------

def test_if_layer_threshold_uses_training_scale_not_scoring_batch_scale():
    """
    Regression test: the Isolation Forest threshold must be compared on the same
    min/max scale it was fit on, not re-derived from whatever batch is being scored.
    Before the fix, a scoring batch with a narrower or shifted score range than the
    training batch silently changed how many accounts crossed the threshold.
    """
    from sklearn.ensemble import IsolationForest
    from score002.if_layer import IsolationForestLayer

    rng = np.random.default_rng(7)
    train_df = pd.DataFrame({
        "x": rng.normal(0, 1, 500),
        "y": rng.normal(0, 1, 500),
        "label_ew_not_paid": 0,
    })
    layer = IsolationForestLayer(outlier_pct=0.08)
    layer._features = ["x", "y"]
    layer._iso = IsolationForest(random_state=0, n_estimators=50).fit(train_df[["x", "y"]])
    layer.fit(train_df, "label_ew_not_paid")
    assert layer._score_min is not None and layer._score_max is not None
    assert layer._threshold is not None

    # Scoring batch with a deliberately much narrower score range than training.
    narrow_df = pd.DataFrame({"x": rng.normal(0, 0.05, 200), "y": rng.normal(0, 0.05, 200)})
    out = layer.score(narrow_df)

    raw = -layer._iso.decision_function(narrow_df[["x", "y"]])
    expected = (raw - layer._score_min) / (layer._score_max - layer._score_min + 1e-9)
    assert np.allclose(out["if_anomaly_score"].values, expected), (
        "scored anomaly values must be normalised on the stored training scale"
    )


# ---------------------------------------------------------------------------
# logic_gate.py: compound-signal promotion
# ---------------------------------------------------------------------------

def test_logic_gate_promotes_medium_to_high_on_two_signals():
    from score002.logic_gate import LogicGateLayer
    layer = LogicGateLayer()
    df = pd.DataFrame([
        {"pipeline_band": "Medium Risk", "bocpd_flag": 1, "if_outlier_flag": 1,
         "contagion_flag": 0, "peer_outlier_flag": 0, "cross_diverger_flag": 0,
         "silent_firsttimer_flag": 0, "ew_band": "Medium Risk"},
        {"pipeline_band": "Medium Risk", "bocpd_flag": 1, "if_outlier_flag": 0,
         "contagion_flag": 0, "peer_outlier_flag": 0, "cross_diverger_flag": 0,
         "silent_firsttimer_flag": 0, "ew_band": "Medium Risk"},
    ])
    scored = layer.score(df)
    assert scored["signal_count"].tolist() == [2, 1]
    band = layer.band_decision(pd.concat([df, scored], axis=1))
    assert band.tolist() == ["High Risk", "Medium Risk"]  # only the 2-signal row is promoted


# ---------------------------------------------------------------------------
# contagion_layer.py: Low -> Medium promotion on group stress
# ---------------------------------------------------------------------------

def test_contagion_layer_promotes_low_to_medium():
    from score002.contagion_layer import ContagionLayer
    layer = ContagionLayer()
    df = pd.DataFrame([
        {"pipeline_band": "Low Risk", "no_payment_flag": 0,
         "group_delinquency_rate_delta": 0.15, "group_any_b2plus": 1,
         "group_delinquency_rate": 0.30, "group_delinquency_rate_delta2": 0.0,
         "branch_overdue_rate_delta": 0.0},
        {"pipeline_band": "Low Risk", "no_payment_flag": 0,
         "group_delinquency_rate_delta": 0.0, "group_any_b2plus": 0,
         "group_delinquency_rate": 0.01, "group_delinquency_rate_delta2": 0.0,
         "branch_overdue_rate_delta": 0.0},
    ])
    scored = layer.score(df)
    band = layer.band_decision(pd.concat([df, scored], axis=1))
    assert band.iloc[0] == "Medium Risk"  # stressed group, currently paying -> promoted
    assert band.iloc[1] == "Low Risk"     # no stress signal -> unchanged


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
