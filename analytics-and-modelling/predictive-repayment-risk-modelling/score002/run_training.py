"""Early Warning - training run."""

from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pandas as pd
from sklearn.metrics import roc_auc_score, average_precision_score

sys.path.insert(0, str(Path(__file__).parent.parent))

from score002.config import (
    EW_TRAIN_PAIRS, EW_VAL_PAIR, EW_TEST_PAIR,
    EW_MODEL_FEATURES, EW_SHOCK_MODE_FEATURES, EW_LABEL_COL, EW_DATA_MANIFEST,
)
from score002.panel import build_pair, build_training_panel
from score002.model import train, save_model, precision_recall_at_k, DEFAULT_HGBC_PARAMS

VERSION = "0.19.0"

PAID_VALUES = {"1 EMI", "Excess Paid"}
SEP_DEMAND  = EW_DATA_MANIFEST["2026-09"]

_OUT_DIR = Path(__file__).parent / "outputs"
HPO_PARAMS_PATH = _OUT_DIR / "best_params_v0.18.0.json"
PHASE0_PATH     = _OUT_DIR / "phase0_audit" / "phase0_decisions.json"


def main():
    print("\n" + "="*70)
    print(f"  SCORE002  EARLY WARNING  {VERSION}  training run")
    print("="*70)

    import json
    hgbc_params   = dict(DEFAULT_HGBC_PARAMS)
    temporal_decay = 0.75

    if HPO_PARAMS_PATH.exists():
        hpo = json.loads(HPO_PARAMS_PATH.read_text())
        best = hpo.get("best_validated", {})
        if best.get("val_f2", best.get("val_auc", 0)) > 0.35:
            p = best["params"]
            cw_pos = int(p.get("class_weight_pos", 120))
            hgbc_params = dict(
                max_iter=500,
                learning_rate=p.get("learning_rate", 0.03),
                max_leaf_nodes=p.get("max_leaf_nodes", 63),
                min_samples_leaf=p.get("min_samples_leaf", 30),
                l2_regularization=p.get("l2_regularization", 0.1),
                max_bins=255,
                class_weight={0: 1, 1: cw_pos},
                random_state=42,
            )
            temporal_decay = p.get("temporal_decay", 0.75)
            print(f"\n[HPO] Loaded best params from {HPO_PARAMS_PATH.name}")
            print(f"  lr={hgbc_params['learning_rate']:.4f}  leaves={hgbc_params['max_leaf_nodes']}  "
                  f"leaf={hgbc_params['min_samples_leaf']}  l2={hgbc_params['l2_regularization']:.3f}  "
                  f"cw={cw_pos}  decay={temporal_decay:.3f}")
        else:
            print(f"\n[HPO] HPO did not beat baseline - using DEFAULT_HGBC_PARAMS")
    else:
        print(f"\n[HPO] {HPO_PARAMS_PATH.name} not found - using DEFAULT_HGBC_PARAMS")

    print("\n[1/5] Building training panel (9 pairs) ...")
    train_df = build_training_panel(EW_TRAIN_PAIRS, current_only=True)

    print("\n[2/5] Building validation set (Jun->Jul - in training; calibration reporting only) ...")
    val_df = build_pair(EW_VAL_PAIR[0], EW_VAL_PAIR[1], current_only=True)

    print("\n[3/5] Building test set (Jul->Aug) ...")
    test_df = build_pair(EW_TEST_PAIR[0], EW_TEST_PAIR[1], current_only=True)

    print(f"\n[4/5] Training SCORE002 {VERSION} ...")
    print(f"  Features: {len(EW_MODEL_FEATURES)} (v0.17.0 - Phase 1 new features included)")
    model, artifact = train(
        train_df=train_df,
        val_df=val_df,
        test_df=test_df,
        version=VERSION,
        obs_months=[p[0] for p in EW_TRAIN_PAIRS],
        val_pair=list(EW_VAL_PAIR),
        test_pair=list(EW_TEST_PAIR),
        hgbc_params=hgbc_params,
        temporal_decay=temporal_decay,
        apply_monotone_cst=True,
        use_recent_month_cal=True,
    )

    avail = [f for f in EW_MODEL_FEATURES if f in test_df.columns]
    test_prob = model.predict_proba(test_df[avail])[:, 1]
    prk = precision_recall_at_k(
        test_df[EW_LABEL_COL].values, test_prob,
        ks=[500, 1000, 2000, 5000, 10000],
    )
    print("\n  Precision@K on Jul->Aug test set:")
    for r in prk:
        print(f"    Top-{r['k']:,}: Prec={r['precision_at_k']:.3f}  Rec={r['recall_at_k']:.3f}")

    try:
        from score002.filters import pre_screen_gate, pre_screen_report
        pre_screen_report(test_df, pre_screen_gate(test_df), label_col=EW_LABEL_COL)
    except Exception as e:
        print(f"  [pre-screen gate] skipped: {e}")

    import json as _json
    _p0 = PHASE0_PATH
    if _p0.exists():
        _d = _json.loads(_p0.read_text())
        HIGH_THRESH = _d.get("p0_6", {}).get("high_threshold",   0.40)
        MED_THRESH  = _d.get("p0_6", {}).get("medium_threshold", 0.18)
    else:
        HIGH_THRESH, MED_THRESH = 0.40, 0.18

    test_labels = test_df[EW_LABEL_COL].values
    n_total_def = int(test_labels.sum())
    high_mask = test_prob >= HIGH_THRESH
    med_mask  = (test_prob >= MED_THRESH) & ~high_mask
    low_mask  = test_prob < MED_THRESH

    print(f"\n  Per-band evaluation (High >= {HIGH_THRESH:.3f} | Medium >= {MED_THRESH:.3f}):")
    print(f"  {'Band':<14}  {'n':>7}  {'%Port':>6}  {'Defaulters':>10}  "
          f"{'Prec':>6}  {'RecShr':>7}  {'AUC':>7}")
    for bname, mask in [("High Risk", high_mask), ("Medium Risk", med_mask), ("Low Risk", low_mask)]:
        n    = mask.sum()
        npos = int(test_labels[mask].sum())
        if n == 0:
            continue
        prec = npos / n
        rsh  = npos / max(n_total_def, 1)
        auc_b = roc_auc_score(test_labels[mask], test_prob[mask]) \
                if 0 < npos < n else float("nan")
        print(f"  {bname:<14}  {n:>7,}  {n/len(test_labels):>6.1%}  {npos:>10,}  "
              f"{prec:>6.3f}  {rsh:>7.3f}  {auc_b:>7.4f}")

    print(f"\n  Total recall coverage: High+Medium = "
          f"{(test_labels[high_mask | med_mask].sum()/max(n_total_def,1)):.2%} of all defaulters")

    try:
        from score002.filters import apply_filters, filter_report
        filter_df = test_df.copy()
        filter_df["risk_band"] = np.where(
            test_prob >= HIGH_THRESH, "High Risk",
            np.where(test_prob >= MED_THRESH, "Medium Risk", "Low Risk")
        )
        filter_df["label"] = test_labels
        orig_band = filter_df["risk_band"].copy()
        upd_band, flt_applied = apply_filters(filter_df, band_col="risk_band")
        filter_report(filter_df, orig_band, upd_band, flt_applied, label_col="label")
        print(f"\n  Per-band after filters:")
        print(f"  {'Band':<14}  {'n':>7}  {'%Port':>6}  {'Defaulters':>10}  "
              f"{'Prec':>6}  {'RecShr':>7}")
        for bname in ["High Risk", "Medium Risk", "Low Risk"]:
            m    = upd_band == bname
            npos = int(test_labels[m].sum())
            n    = m.sum()
            if n == 0:
                continue
            print(f"  {bname:<14}  {n:>7,}  {n/len(test_labels):>6.1%}  {npos:>10,}  "
                  f"{npos/n:>6.3f}  {npos/max(n_total_def,1):>7.3f}")
    except Exception as e:
        print(f"  [filters] skipped: {e}")

    save_model(model, artifact)

    print("\n[5/5] Sep 2026 holdout evaluation ...")
    try:
        aug_df = build_pair("2026-08", "2026-08", current_only=True)
        sep_raw = pd.read_excel(SEP_DEMAND, engine="pyxlsb", sheet_name="Demand")
        sep_raw["account_no"] = sep_raw["ACCOUNT NO"].astype(str).str.strip()
        sep_raw["label_sep"]  = (~sep_raw["Deposit Status"].isin(PAID_VALUES)).astype(int)
        sep_sub = sep_raw[["account_no", "label_sep"]]

        scored = aug_df.copy()
        avail_aug = [f for f in EW_MODEL_FEATURES if f in scored.columns]
        scored["ew_risk_score"] = model.predict_proba(scored[avail_aug])[:, 1]
        merged = scored.merge(sep_sub, on="account_no", how="inner")
        n_matched = len(merged)
        if merged["label_sep"].sum() > 0:
            sep_auc = roc_auc_score(merged["label_sep"], merged["ew_risk_score"])
            sep_ap  = average_precision_score(merged["label_sep"], merged["ew_risk_score"])
            print(f"  Sep holdout: n={n_matched:,}  AUC={sep_auc:.4f}  AP={sep_ap:.4f}")
            print(f"  v0.17.0 baseline: AUC=0.8590  AP=0.4023  Sep holdout AUC=0.8441")
            delta_auc = sep_auc - 0.8441
            delta_ap  = sep_ap  - 0.4023
            print(f"  Delta vs v0.17.0: AUC={delta_auc:+.4f}  AP={delta_ap:+.4f}")
            prk_sep = precision_recall_at_k(
                merged["label_sep"].values, merged["ew_risk_score"].values,
                ks=[500, 1000, 2000, 5000, 10000],
            )
            print("\n  Precision@K on Sep 2026 holdout:")
            print(f"  {'K':>8}  {VERSION+' Prec':>12}  {'v0.12.0 Prec':>13}  {VERSION+' Rec':>11}")
            baselines = {500: 0.773, 1000: 0.740, 2000: 0.636, 5000: 0.542, 10000: 0.400}
            for r in prk_sep:
                base = baselines.get(r["k"], "-")
                print(f"  Top-{r['k']:>5,}: {r['precision_at_k']:>11.3f}  {base:>13}  {r['recall_at_k']:>10.3f}")
    except Exception as e:
        print(f"  Sep holdout skipped: {e}")

    print(f"\n[6/6] Training shock-mode sub-model ({len(EW_SHOCK_MODE_FEATURES)} features) ...")
    SHOCK_VERSION = f"{VERSION}-shock"
    shock_model, shock_artifact = train(
        train_df=train_df,
        val_df=val_df,
        test_df=test_df,
        version=SHOCK_VERSION,
        obs_months=[p[0] for p in EW_TRAIN_PAIRS],
        val_pair=list(EW_VAL_PAIR),
        test_pair=list(EW_TEST_PAIR),
        features=EW_SHOCK_MODE_FEATURES,
        hgbc_params=hgbc_params,
        temporal_decay=temporal_decay,
        apply_monotone_cst=True,
        use_recent_month_cal=True,
    )

    avail_shock = [f for f in EW_SHOCK_MODE_FEATURES if f in test_df.columns]
    shock_prob = shock_model.predict_proba(test_df[avail_shock])[:, 1]
    prk_shock = precision_recall_at_k(
        test_df[EW_LABEL_COL].values, shock_prob,
        ks=[500, 1000, 2000, 5000, 10000],
    )
    print("\n  Precision@K on Jul->Aug test set (shock-mode):")
    for r in prk_shock:
        print(f"    Top-{r['k']:,}: Prec={r['precision_at_k']:.3f}  Rec={r['recall_at_k']:.3f}")

    save_model(shock_model, shock_artifact)
    print(f"  Shock-mode sub-model saved: score002/model_registry/{SHOCK_VERSION}/")

    print("\n" + "="*70)
    print(f"  SCORE002 {VERSION} TRAINING COMPLETE")
    print(f"  Val  AUC={artifact.val_metrics['roc_auc']}  AP={artifact.val_metrics['avg_precision']}")
    print(f"  Test AUC={artifact.test_metrics['roc_auc']}  AP={artifact.test_metrics['avg_precision']}")
    print(f"  Pos rate (train): {artifact.pos_rate_train:.2%}")
    print(f"  Features (normal): {len(EW_MODEL_FEATURES)}")
    print(f"  Features (shock):  {len(EW_SHOCK_MODE_FEATURES)}")
    print(f"  Registry: score002/model_registry/{VERSION}/")
    print(f"  Shock registry: score002/model_registry/{SHOCK_VERSION}/")
    print("="*70)


if __name__ == "__main__":
    main()
