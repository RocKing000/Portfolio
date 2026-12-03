"""
Aug 2026 scoring run + comparison against Sep 2026 actuals.

Produces:
  data/output/<VERSION>/2026-08/scored_accounts.csv  — ML scores + policy flags
  data/output/<VERSION>/2026-08/comparison_report.csv — head-to-head vs existing model
  data/output/<VERSION>/2026-08/eval_summary.json     — metrics summary

Ground truth: actual_not_paid=1 means the account did NOT pay in Sep 2026.
This is the POSITIVE class for collection: we want to identify non-payers.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).parent.parent))

from score001.config import DATA_MANIFEST
from score001.features import run_feature_engineering
from score001.model import load_model, score as score_model, precision_recall_at_k
from score001.constraints import PolicyEngine
from score001.evaluation import (
    confusion_matrix_stats, metrics_with_ci, mcnemar_test,
    cost_sensitivity, optimal_threshold, lift_table,
)
from score001.validation import SafeModeError

VERSION    = "0.2.0"
SNAP_MONTH = "2026-08"
OBS_DATE   = pd.Timestamp("2026-08-31")
ACTUALS_PATH = Path("data/Demand/compare/output/account_level_validated.csv")
OUTPUT_DIR   = Path("data/output") / VERSION / SNAP_MONTH


def main():
    print("\n" + "="*70)
    print(f"  SCORE001  SCORING + EVALUATION  version={VERSION}  snap={SNAP_MONTH}")
    print("="*70)

    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)

    # -------------------------------------------------------------------------
    # 1. Load model
    # -------------------------------------------------------------------------
    model, artifact = load_model(VERSION)
    print(f"  [MODEL] Loaded v{VERSION}  (trained obs={artifact.obs_month}  "
          f"AUC={artifact.test_metrics['roc_auc']})")

    # -------------------------------------------------------------------------
    # 2. Load + score Aug 2026
    # -------------------------------------------------------------------------
    aug_path = DATA_MANIFEST[SNAP_MONTH]
    print(f"\n  [DATA] Loading {aug_path.name}...")
    aug_raw = pd.read_excel(aug_path)
    print(f"  [DATA] {len(aug_raw):,} rows loaded")

    print("  [FEATURES] Engineering Aug 2026...")
    aug_eng = run_feature_engineering(
        aug_raw, obs_date=OBS_DATE, snap_month=SNAP_MONTH,
        validate=True, block_on_critical=False,   # warn but continue
    )
    print(f"  [FEATURES] After filter+dedup: {len(aug_eng):,} rows")

    # Filter to eligible_coll (dpd > 0)
    aug_elig = aug_eng[pd.to_numeric(aug_eng["dpd"], errors="coerce") > 0].copy()
    print(f"  [FILTER] dpd>0 eligible: {len(aug_elig):,}")

    # Score
    # score001_prob = P(recovery | account) — high score = likely to pay without intervention
    # For collection prioritization we want accounts LEAST likely to recover on their own.
    # collection_priority = 1 - score001_prob  (high = needs collection effort)
    aug_scored = score_model(model, aug_elig, features=artifact.feature_names)
    aug_scored["coll_priority"]      = 1.0 - aug_scored["score001_prob"]
    aug_scored["coll_priority_rank"] = aug_scored["coll_priority"].rank(
        ascending=False, method="first").astype(int)

    # Apply policy — note: C003 (DPD>720) is a CANDIDATE rule pending compliance sign-off.
    # For this portfolio, long-overdue accounts still receive monthly demand notices.
    # Exclude C003 from the live scoring run until compliance confirms the threshold.
    from score001.constraints import DEFAULT_RULES
    scoring_rules = [r for r in DEFAULT_RULES if r.rule_id != "C003"]
    engine    = PolicyEngine(rules=scoring_rules)
    aug_final = engine.evaluate_batch(aug_scored)

    # Save scored list (no borrower_name in output)
    out_cols = ["account_no", "score001_prob", "coll_priority", "coll_priority_rank",
                "eligible", "intervention_action", "reason_code",
                "dpd", "branch", "state", "group_id",
                "group_delinquency_rate", "branch_overdue_rate"]
    out_cols = [c for c in out_cols if c in aug_final.columns]
    aug_final[out_cols].to_csv(OUTPUT_DIR / "scored_accounts.csv", index=False)
    print(f"  [OUTPUT] scored_accounts.csv written ({len(aug_final):,} rows)")

    # -------------------------------------------------------------------------
    # 3. Merge with Sep actuals
    # -------------------------------------------------------------------------
    print(f"\n  [ACTUALS] Loading {ACTUALS_PATH}...")
    actuals = pd.read_csv(ACTUALS_PATH)
    # actual_not_paid=1 means didn't pay = POSITIVE class (what collection targets)
    print(f"  [ACTUALS] {len(actuals):,} rows  |  "
          f"actual_not_paid rate: {actuals['actual_not_paid'].mean():.2%}")

    # Normalise account_no to string in both before merging
    aug_final["account_no"] = aug_final["account_no"].astype(str).str.strip()
    actuals["account_no"]   = actuals["account_no"].astype(str).str.strip()

    merged = aug_final.merge(
        actuals[["account_no", "pred_existing", "actual_not_paid", "aug_dpd"]],
        on="account_no", how="inner",
    )
    print(f"  [MERGE] Matched {len(merged):,} accounts "
          f"(aug_final={len(aug_final):,}, actuals={len(actuals):,})")

    y_true          = merged["actual_not_paid"].values.astype(float)
    # collection_priority = P(non-recovery) = 1 - score001_prob
    # Use this for ranking and threshold comparison (high = more likely to need collection)
    y_prob_coll     = merged["coll_priority"].values        # P(won't pay)
    y_prob_recovery = merged["score001_prob"].values        # P(will pay)
    y_pred_ml       = (y_prob_coll >= 0.5).astype(int)     # threshold on non-recovery prob
    y_pred_ex       = merged["pred_existing"].values.astype(float)

    # -------------------------------------------------------------------------
    # 4. Head-to-head metrics
    # -------------------------------------------------------------------------
    print("\n  [EVAL] Head-to-head comparison:")

    ml_stats  = metrics_with_ci(y_true, y_pred_ml)
    ex_stats  = metrics_with_ci(y_true, y_pred_ex.astype(int))
    mc        = mcnemar_test(y_true, y_pred_ex.astype(int), y_pred_ml)

    for label, stats in [(f"ML v{VERSION} (thr=0.5)", ml_stats), ("Existing vendor", ex_stats)]:
        print(f"  {label}:")
        print(f"    Prec={stats['precision']:.4f} [{stats['precision_ci95'][0]:.4f}-{stats['precision_ci95'][1]:.4f}]  "
              f"Rec={stats['recall']:.4f} [{stats['recall_ci95'][0]:.4f}-{stats['recall_ci95'][1]:.4f}]  "
              f"F1={stats['f1']:.4f}  N={stats['N']:,}")
        print(f"    TP={stats['TP']:,}  FP={stats['FP']:,}  FN={stats['FN']:,}  TN={stats['TN']:,}")

    print(f"\n  McNemar (disagree pop): b={mc['b']:,} c={mc['c']:,}  "
          f"chi2={mc['chi2']}  p={mc['p_value']}  sig={mc['significant']}")

    # Optimal threshold for ML model at 1.2:1 FN:FP cost ratio
    opt = optimal_threshold(y_true, y_prob_coll, fn_fp_ratio=1.2)
    print(f"\n  [COST] Optimal threshold at FN:FP=1.2:  "
          f"thr={opt['threshold']}  cost={opt['total_cost']}  "
          f"prec={opt['precision']}  rec={opt['recall']}")

    y_pred_ml_opt = (y_prob_coll >= float(opt["threshold"])).astype(int)
    ml_opt_stats  = metrics_with_ci(y_true, y_pred_ml_opt)

    # Precision@K ranked by collection_priority (= 1 - recovery_prob)
    # High coll_priority = most likely non-payer = top of collection list
    prk = precision_recall_at_k(
        y_true, y_prob_coll,
        ks=[1000, 2000, 5000, 10000, 20000, len(merged)],
    )
    print("\n  [EVAL] ML model Precision@K (Sep actuals):")
    for row in prk:
        print(f"    Top-{row['k']:,}: Prec={row['precision_at_k']:.3f}  Rec={row['recall_at_k']:.3f}")

    # -------------------------------------------------------------------------
    # 5. Save comparison report
    # -------------------------------------------------------------------------
    comparison_rows = []
    for acct_row in merged.itertuples():
        comparison_rows.append({
            "account_no":       acct_row.account_no,
            "score001_prob":    round(float(acct_row.score001_prob), 4),
            "coll_priority":    round(float(acct_row.coll_priority), 4),
            "coll_priority_rank": int(acct_row.coll_priority_rank),
            "pred_ml_05":       int(y_pred_ml[acct_row.Index - merged.index[0]]),
            "pred_existing":    int(acct_row.pred_existing),
            "actual_not_paid":  int(acct_row.actual_not_paid),
            "eligible":         bool(acct_row.eligible),
            "reason_code":      acct_row.reason_code,
            "aug_dpd":          acct_row.aug_dpd,
        })
    pd.DataFrame(comparison_rows).to_csv(OUTPUT_DIR / "comparison_report.csv", index=False)
    print(f"\n  [OUTPUT] comparison_report.csv written")

    # -------------------------------------------------------------------------
    # 6. Save eval summary JSON
    # -------------------------------------------------------------------------
    summary = {
        "version":       VERSION,
        "snap_month":    SNAP_MONTH,
        "n_scored":      len(aug_final),
        "n_matched":     len(merged),
        "actual_not_paid_rate": round(float(y_true.mean()), 4),
        "ml_at_coll_priority_050": {
            "note": "threshold on coll_priority = 1 - score001_prob",
            "threshold": 0.5,
            **{k: v for k, v in ml_stats.items() if k not in ("precision_ci95","recall_ci95")},
        },
        "ml_at_optimal": {
            "note": "optimal threshold on coll_priority",
            "threshold": float(opt["threshold"]),
            **{k: v for k, v in ml_opt_stats.items() if k not in ("precision_ci95","recall_ci95")},
        },
        "existing_vendor": {
            **{k: v for k, v in ex_stats.items() if k not in ("precision_ci95","recall_ci95")},
        },
        "mcnemar":        mc,
        "precision_at_k": prk,
        "cost_optimal":   opt,
    }
    (OUTPUT_DIR / "eval_summary.json").write_text(
        json.dumps(summary, indent=2, default=str)
    )
    print(f"  [OUTPUT] eval_summary.json written")

    # -------------------------------------------------------------------------
    # 7. Final summary
    # -------------------------------------------------------------------------
    print("\n" + "="*70)
    print("  SCORING COMPLETE")
    print(f"  ML v{VERSION} (thr=0.50):  Prec={ml_stats['precision']:.3f}  "
          f"Rec={ml_stats['recall']:.3f}  F1={ml_stats['f1']:.3f}")
    print(f"  ML v{VERSION} (optimal):   Prec={ml_opt_stats['precision']:.3f}  "
          f"Rec={ml_opt_stats['recall']:.3f}  F1={ml_opt_stats['f1']:.3f}  "
          f"thr={opt['threshold']}")
    print(f"  Existing vendor:        Prec={ex_stats['precision']:.3f}  "
          f"Rec={ex_stats['recall']:.3f}  F1={ex_stats['f1']:.3f}")
    print(f"  McNemar p={mc['p_value']}  significant={mc['significant']}")
    print(f"  Output -> {OUTPUT_DIR}")
    print("="*70)


if __name__ == "__main__":
    main()
