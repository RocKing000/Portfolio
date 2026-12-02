"""
SCORE002 Early Warning: training run for v0.20.0 (R1 recipe, reduced feature set, 2026-only training window).

What is different from run_training.py (v0.19.0)
  * Features: config.EW_MODEL_FEATURES (27) instead of the frozen 57 (config.EW_MODEL_FEATURES_V19).
    The 30 removed features are listed in config.EW_FEATURES_REMOVED_ALL (12 from the no-retrain ablation + 18 from R1).
  * R1 recipe (default): the v0.19.0 tuned parameters (resolved from the same HPO file) with class weight 1:1,
    no temporal decay, 500 iterations, raw (uncalibrated) score, no calibration hold-out (fit on every training row).
    Tiers for a raw score are rank-based (config.LEAN_TIERS: top 1,000 High, next 2,500 Medium).
  * Training rows: config.train_pairs() = obs Jan..Jun 2026 (outcomes Feb..Jul). 2025 months are lookback history
    only, never training rows. The July snapshot is scored for August and is not a training row.
  * Writes NEW registry versions (0.20.0 and 0.20.0-shock) and refuses to run if either exists.
    Version 0.19.0 and 0.19.0-shock are never touched, so rollback is just pointing the score version back.
  * Prints a side-by-side check against 0.19.0 on the test month (AUC, AP, precision@K, rank-tier results, list overlap).
  * Verifies the feature list stored with each saved model equals the config list.

Usage
  py score002/run_training_v020.py --dry-run          # prints the setup and the checks, builds and trains nothing
  py score002/run_training_v020.py                    # full training run (R1 recipe)
  py score002/run_training_v020.py --recipe v19       # same features and the v0.19.0 recipe (calibrated, decay, all v19 pairs)

Notes
  * Data source: score002.data_store.panel_store.build_pair_from_store when it is importable (parquet panel store),
    otherwise the Excel path in score002.panel.
  * The test pair is a development month (see config), so the side-by-side is development evidence, not an untouched test.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from sklearn.metrics import roc_auc_score, average_precision_score

sys.path.insert(0, str(Path(__file__).parent.parent))

from score002.config import (
    EW_TRAIN_PAIRS_V19, EW_TEST_PAIR, EW_REGISTRY_DIR, LEAN_TIERS, TRAIN_FLOOR_OBS, AS_OF_LABEL_MONTH,
    EW_MODEL_FEATURES, EW_MODEL_FEATURES_V19, EW_FEATURES_REMOVED_ALL as EW_FEATURES_REMOVED,
    EW_SHOCK_MODE_FEATURES, EW_LABEL_COL, train_pairs,
)
from score002.model import train, save_model, load_model, precision_recall_at_k, DEFAULT_HGBC_PARAMS, rank_tiers

VERSION = "0.20.0"
BASELINE_VERSION = "0.19.0"
SHOCK_VERSION = f"{VERSION}-shock"
KS = [500, 1000, 2000, 5000, 10000]

# Same source as run_training.py, so the parameters are resolved exactly as v0.19.0 resolved them
HPO_PARAMS_PATH = Path(__file__).parent / "outputs" / "best_params_v0.18.0.json"


def _v19_recipe():
    """HPO params and decay exactly as run_training.py resolves them."""
    params, decay = dict(DEFAULT_HGBC_PARAMS), 0.75
    if HPO_PARAMS_PATH.exists():
        best = json.loads(HPO_PARAMS_PATH.read_text()).get("best_validated", {})
        if best.get("val_f2", best.get("val_auc", 0)) > 0.35:
            p = best["params"]
            params = dict(
                max_iter=500, learning_rate=p.get("learning_rate", 0.03),
                max_leaf_nodes=p.get("max_leaf_nodes", 63), min_samples_leaf=p.get("min_samples_leaf", 30),
                l2_regularization=p.get("l2_regularization", 0.1), max_bins=255,
                class_weight={0: 1, 1: int(p.get("class_weight_pos", 120))}, random_state=42,
            )
            decay = p.get("temporal_decay", 0.75)
    return params, decay


def recipe(name: str):
    """Returns (hgbc_params, temporal_decay, calibrate, training_pairs)."""
    params, decay = _v19_recipe()
    if name == "r1":
        params = dict(params)
        params["class_weight"] = {0: 1, 1: 1}
        params["max_iter"] = 500
        return params, 1.0, False, train_pairs()
    return params, decay, True, list(EW_TRAIN_PAIRS_V19)


def _store_loader():
    """Parquet panel store when importable (data layer), else None (Excel path in score002.panel)."""
    try:
        from score002.data_store.panel_store import build_pair_from_store
        return build_pair_from_store
    except Exception:
        return None


def load_pair(t: str, t1: str) -> pd.DataFrame:
    fn = _store_loader()
    if fn is not None:
        df = fn(t, t1, current_only=True)
        if "obs_month" not in df.columns:
            df = df.assign(obs_month=t)
        return df
    from score002.panel import build_pair
    return build_pair(t, t1, current_only=True)


def load_training(pairs) -> pd.DataFrame:
    if _store_loader() is not None:
        return pd.concat([load_pair(t, t1) for t, t1 in pairs], ignore_index=True)
    from score002.panel import build_training_panel
    return build_training_panel(pairs, current_only=True)


def preflight(recipe_name: str) -> None:
    """Fail early on anything that would waste a long run."""
    removed_missing = [f for f in EW_FEATURES_REMOVED if f not in EW_MODEL_FEATURES_V19]
    still_present = [f for f in EW_FEATURES_REMOVED if f in EW_MODEL_FEATURES]
    assert not removed_missing, f"removed features not in the frozen list: {removed_missing}"
    assert not still_present, f"removed features still in EW_MODEL_FEATURES: {still_present}"
    assert len(EW_MODEL_FEATURES) == len(EW_MODEL_FEATURES_V19) - len(EW_FEATURES_REMOVED), "feature count mismatch"
    for v in (VERSION, SHOCK_VERSION):
        if (EW_REGISTRY_DIR / v).exists():
            raise SystemExit(f"[ABORT] registry version {v} already exists; pick a new version or remove it deliberately")
    for v in (BASELINE_VERSION, f"{BASELINE_VERSION}-shock"):
        assert (EW_REGISTRY_DIR / v / "model.joblib").exists(), f"baseline {v} missing from the registry"
    params, decay, calibrate, pairs = recipe(recipe_name)
    if recipe_name == "r1":
        assert pairs and pairs[0][0] == TRAIN_FLOOR_OBS, f"first training pair must start at {TRAIN_FLOOR_OBS}: {pairs[:1]}"
        assert all(t >= TRAIN_FLOOR_OBS and t1 <= AS_OF_LABEL_MONTH for t, t1 in pairs), "pair outside the 2026-only / as-of window"
        assert not any(t.startswith("2025") for t, _ in pairs), "a 2025 observation month is in the training pairs"
        assert all(t1 < EW_TEST_PAIR[1] for _, t1 in pairs), "the test outcome month leaks into training"
    print(f"  Features: {len(EW_MODEL_FEATURES_V19)} (v{BASELINE_VERSION}) -> {len(EW_MODEL_FEATURES)} (v{VERSION}); shock set {len(EW_SHOCK_MODE_FEATURES)}")
    print(f"  Removed ({len(EW_FEATURES_REMOVED)}): {', '.join(EW_FEATURES_REMOVED)}")
    print(f"  Recipe {recipe_name}: class_weight={params.get('class_weight')}  lr={params.get('learning_rate')}  leaves={params.get('max_leaf_nodes')}  "
          f"iters={params.get('max_iter')}  decay={decay}  score={'calibrated' if calibrate else 'raw'}")
    print(f"  Training pairs ({len(pairs)}): {pairs[0][0]}->{pairs[0][1]} ... {pairs[-1][0]}->{pairs[-1][1]}   test pair: {EW_TEST_PAIR[0]}->{EW_TEST_PAIR[1]}")
    print(f"  Rank tiers for raw scores: top {LEAN_TIERS['high']:,} High, next {LEAN_TIERS['medium']:,} Medium")
    print(f"  Data source: {'parquet panel store (score002.data_store.panel_store)' if _store_loader() is not None else 'Excel path (score002.panel); panel store not importable'}")


def assert_data_cutoff(train_df, val_df, test_df, pairs, recipe_name):
    """Data-level guard: the frames actually loaded must contain nothing beyond the July cutoff for fitting.
    Training rows: obs months Jan..Jun only (their outcomes are Feb..Jul). The July snapshot (outcome August) is scoring/test only."""
    if recipe_name != "r1":
        return
    expected = sorted({t for t, _ in pairs})
    got = sorted(train_df["obs_month"].astype(str).unique())
    last_allowed_obs = max(t for t, _ in pairs)                      # last observation month whose outcome is <= AS_OF_LABEL_MONTH
    assert got == expected, f"training frame months {got} differ from the allowed pairs {expected}"
    assert got[-1] <= last_allowed_obs and got[0] >= TRAIN_FLOOR_OBS, f"training months outside the window: {got}"
    assert all(m < EW_TEST_PAIR[0] for m in got), f"a training month reaches the scoring/test snapshot {EW_TEST_PAIR[0]}: {got}"
    test_months = sorted(test_df["obs_month"].astype(str).unique())
    assert test_months == [EW_TEST_PAIR[0]], f"test frame months {test_months} are not just {EW_TEST_PAIR[0]}"
    assert set(val_df["obs_month"].astype(str).unique()) <= set(got), "reporting slice contains months that are not in training"
    print(f"  [CUTOFF OK] fitting uses obs months {got[0]}..{got[-1]} (outcomes through {AS_OF_LABEL_MONTH}); "
          f"{EW_TEST_PAIR[0]} snapshot is test only; nothing from later months is loaded for fitting")


def check_saved_features(artifact, expected, tag):
    got = list(artifact.features)
    if got != list(expected):
        missing = [f for f in expected if f not in got]
        extra = [f for f in got if f not in expected]
        print(f"  [WARN] {tag}: stored feature list differs from config (missing from data: {missing}; unexpected: {extra})")
    else:
        print(f"  [OK] {tag}: stored feature list equals config ({len(got)} features)")


def tier_report(y, s, tag):
    hi, md = LEAN_TIERS["high"], LEAN_TIERS["medium"]
    t = rank_tiers(s, hi, md)
    out = []
    for name, mask in (("High", t == "High Risk"), ("High+Medium", t != "Low Risk")):
        n, tp = int(mask.sum()), int(y[mask].sum())
        out.append(f"{name}: {n:,} flagged, {tp:,} caught, hit {tp / max(n, 1):.3f}, coverage {tp / max(int(y.sum()), 1):.3f}")
    print(f"  {tag:<10} " + "  |  ".join(out))


def side_by_side(new_model, new_art, base_model, base_art, df):
    y = df[EW_LABEL_COL].values
    s_new = new_model.predict_proba(df[[f for f in new_art.features if f in df.columns]])[:, 1]
    s_old = base_model.predict_proba(df[[f for f in base_art.features if f in df.columns]])[:, 1]
    print(f"\n  Side by side on the test month (n={len(y):,}, positives={int(y.sum()):,})")
    print(f"  {'':<10}{'AUC':>8}{'AP':>8}" + "".join(f"{'P@' + str(k):>9}" for k in KS))
    out = {}
    for tag, s in ((BASELINE_VERSION, s_old), (VERSION, s_new)):
        prk = {r["k"]: r["precision_at_k"] for r in precision_recall_at_k(y, s, ks=KS)}
        auc, ap = roc_auc_score(y, s), average_precision_score(y, s)
        out[tag] = (auc, ap, prk)
        print(f"  {tag:<10}{auc:>8.4f}{ap:>8.4f}" + "".join(f"{prk[k]:>9.3f}" for k in KS))
    print("\n  Rank tiers (equal list sizes for both models):")
    tier_report(y, s_old, BASELINE_VERSION); tier_report(y, s_new, VERSION)
    for k in (1000, 2500):
        a, b = set(np.argsort(-s_old, kind="stable")[:k]), set(np.argsort(-s_new, kind="stable")[:k])
        print(f"  Top-{k:,} list overlap (Jaccard): {len(a & b) / len(a | b):.3f}")
    d_auc, d_ap = out[VERSION][0] - out[BASELINE_VERSION][0], out[VERSION][1] - out[BASELINE_VERSION][1]
    print(f"  Delta AUC {d_auc:+.4f}   Delta AP {d_ap:+.4f}   (gate: no worse than about -0.003 on both)")


def main(dry_run: bool, recipe_name: str):
    print("\n" + "=" * 70)
    print(f"  SCORE002  EARLY WARNING  {VERSION}  training run{'  (DRY RUN)' if dry_run else ''}")
    print("=" * 70)
    preflight(recipe_name)
    if dry_run:
        print("\n  Dry run: checks passed, nothing built or trained.")
        return

    hgbc_params, temporal_decay, calibrate, pairs = recipe(recipe_name)

    print(f"\n[1/5] Building training panel ({len(pairs)} pairs) ...")
    train_df = load_training(pairs)
    print("\n[2/5] Reporting slice: last training month (in-sample, reporting only) ...")
    last = sorted(train_df["obs_month"].unique())[-1]
    val_df = train_df[train_df["obs_month"] == last].copy()
    print(f"\n[3/5] Building test month ({EW_TEST_PAIR[0]} -> {EW_TEST_PAIR[1]}) ...")
    test_df = load_pair(EW_TEST_PAIR[0], EW_TEST_PAIR[1])
    assert_data_cutoff(train_df, val_df, test_df, pairs, recipe_name)

    print(f"\n[4/5] Training SCORE002 {VERSION} ({len(EW_MODEL_FEATURES)} features, {'raw score' if not calibrate else 'calibrated'}) ...")
    kw = dict(train_df=train_df, val_df=val_df, test_df=test_df, obs_months=[p[0] for p in pairs],
              val_pair=[last], test_pair=list(EW_TEST_PAIR), hgbc_params=hgbc_params,
              temporal_decay=temporal_decay, apply_monotone_cst=True, use_recent_month_cal=calibrate, calibrate=calibrate)
    model, artifact = train(version=VERSION, features=EW_MODEL_FEATURES, **kw)
    check_saved_features(artifact, EW_MODEL_FEATURES, VERSION)

    base_model, base_art = load_model(BASELINE_VERSION)
    side_by_side(model, artifact, base_model, base_art, test_df)

    save_model(model, artifact)          # new version; save_model never overwrites without overwrite=True

    print(f"\n[5/5] Training shock-mode sub-model ({len(EW_SHOCK_MODE_FEATURES)} features) ...")
    shock_model, shock_art = train(version=SHOCK_VERSION, features=EW_SHOCK_MODE_FEATURES, **kw)
    check_saved_features(shock_art, EW_SHOCK_MODE_FEATURES, SHOCK_VERSION)
    save_model(shock_model, shock_art)

    print("\n" + "=" * 70)
    print(f"  SCORE002 {VERSION} TRAINING COMPLETE   (score type: {artifact.score_type})")
    print(f"  Test AUC={artifact.test_metrics['roc_auc']}  AP={artifact.test_metrics['avg_precision']}")
    print(f"  Registry: {EW_REGISTRY_DIR / VERSION}   and   {EW_REGISTRY_DIR / SHOCK_VERSION}")
    print(f"  To go live: set the score version to {VERSION} in run_scoring.py (rank tiers apply automatically for raw scores).")
    print(f"  Rollback: set it back to {BASELINE_VERSION}; the {BASELINE_VERSION} files are untouched.")
    print("=" * 70)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry-run", action="store_true", help="run the checks and print the setup only")
    ap.add_argument("--recipe", choices=["r1", "v19"], default="r1", help="r1 (default): raw score, class weight 1:1, no decay; v19: previous recipe")
    a = ap.parse_args()
    main(a.dry_run, a.recipe)
