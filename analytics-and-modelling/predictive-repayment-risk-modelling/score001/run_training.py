"""
SCORE001 training run: Jan 2026 observation, sustained label (T+3, T+4, T+5).

Run from repo root:
  python -I -m score001.run_training

Observation month  : 2026-01 (January 2026)
Label outcome      : label_coll_sustained — dpd==0 at Apr, May, Jun 2026
Eligible accounts  : dpd > 0 at Jan 2026 (already-delinquent; Collection Prioritization)

Output: score001/model_registry/0.1.0/
"""

from __future__ import annotations

import json
import sys
import warnings
from pathlib import Path

import pandas as pd
import numpy as np

# ensure repo root is on path when run as a script
sys.path.insert(0, str(Path(__file__).parent.parent))

from score001.config import DATA_MANIFEST, MODEL_FEATURES
from score001.features import run_feature_engineering, build_feature_matrix
from score001.labels import build_all_labels, audit_labels
from score001.model import train as train_model, save_model, list_versions
from score001.validation import assert_no_future_leakage, SafeModeError
from score001.evaluation import evaluate_model, confusion_matrix_stats
from score001.model import precision_recall_at_k

OBS_MONTH  = "2026-01"
OBS_DATE   = pd.Timestamp("2026-01-31")
VERSION    = "0.1.0"
LABEL_COL  = "label_coll_sustained"

# Panel months needed: obs + T+1…T+5 for full label set
PANEL_MONTHS = ["2026-01", "2026-02", "2026-03", "2026-04", "2026-05", "2026-06"]


def load_panel() -> pd.DataFrame:
    """Load and stack monthly demand files into a panel dataframe."""
    frames = []
    for m in PANEL_MONTHS:
        if m not in DATA_MANIFEST:
            warnings.warn(f"  [DATA] {m} not in manifest — skipping")
            continue
        path = DATA_MANIFEST[m]
        if not path.exists():
            warnings.warn(f"  [DATA] File not found for {m}: {path} — skipping")
            continue
        df = pd.read_excel(path)
        df["snapshot_month"] = pd.to_datetime(m)
        frames.append(df)
        print(f"  [DATA] Loaded {m}: {len(df):,} rows  ({path.name})")
    if not frames:
        raise RuntimeError("No panel data loaded.")
    panel = pd.concat(frames, ignore_index=True)
    print(f"  [DATA] Panel total: {len(panel):,} rows across {len(frames)} months")
    return panel


def main():
    print("\n" + "="*70)
    print("  SCORE001  TRAINING RUN")
    print(f"  obs_month={OBS_MONTH}  label={LABEL_COL}  version={VERSION}")
    print("="*70)

    # -------------------------------------------------------------------------
    # 1. Load panel
    # -------------------------------------------------------------------------
    panel = load_panel()

    # Normalize panel snapshot_month column, then normalize all column names
    panel["snapshot_month"] = pd.to_datetime(panel["snapshot_month"])
    from score001.features import normalize_columns as _norm
    panel = _norm(panel)
    # Restore snapshot_month after normalization (it's not in COLUMN_MAP so it survives)
    if "snapshot_month" not in panel.columns:
        raise RuntimeError("snapshot_month column lost during normalization")

    # -------------------------------------------------------------------------
    # 2. Observation snapshot → feature engineering
    # -------------------------------------------------------------------------
    obs_raw = panel[panel["snapshot_month"] == pd.to_datetime(OBS_MONTH)].copy()
    print(f"\n  [FEATURES] Engineering {len(obs_raw):,} Jan 2026 rows...")
    obs_eng = run_feature_engineering(
        obs_raw,
        obs_date=OBS_DATE,
        snap_month=OBS_MONTH,
        validate=True,
        block_on_critical=True,
    )
    print(f"  [FEATURES] After filter+dedup: {len(obs_eng):,} rows")

    # -------------------------------------------------------------------------
    # 3. Temporal leakage check
    # Use normalized obs_eng (has account_no); normalize apr subset for the check
    # -------------------------------------------------------------------------
    apr_df = panel[panel["snapshot_month"] == pd.to_datetime("2026-04")].copy()
    if len(apr_df) > 0:
        apr_norm = apr_df  # already normalized via panel normalization above
        assert_no_future_leakage(obs_eng, apr_norm, OBS_MONTH, "2026-04")
        print("  [TEMPORAL] No leakage detected — outcome month > obs month [OK]")

    # -------------------------------------------------------------------------
    # 4. Build labels
    # -------------------------------------------------------------------------
    print("\n  [LABELS] Building labels on panel...")
    obs_labeled = build_all_labels(obs_eng, panel, pd.to_datetime(OBS_MONTH))

    label_audit = audit_labels(
        obs_labeled,
        ["label_coll", "label_coll_sustained", "label_ew_3m", "label_ew_6m"],
    )
    print("  [LABELS] Audit:")
    for lc, stat in label_audit.items():
        print(f"    {lc}: {stat}")

    # -------------------------------------------------------------------------
    # 5. Filter to eligible_coll (dpd > 0 at obs) — SCORE001 population
    # -------------------------------------------------------------------------
    eligible = obs_labeled[pd.to_numeric(obs_labeled["dpd"], errors="coerce") > 0].copy()
    print(f"\n  [FILTER] eligible_coll (dpd>0): {len(eligible):,} / {len(obs_labeled):,}")

    # Fall back to label_coll if sustained label not available
    active_label = LABEL_COL
    if LABEL_COL not in eligible.columns or eligible[LABEL_COL].notna().sum() < 500:
        warnings.warn(
            f"{LABEL_COL} not available or too few labeled rows. "
            "Falling back to label_coll (T+3 snapshot only).",
            UserWarning,
        )
        active_label = "label_coll"

    n_label = eligible[active_label].notna().sum()
    if n_label < 1000:
        raise SafeModeError(
            f"Only {n_label} labeled rows for {active_label}. "
            "Check that Apr 2026 panel month loaded correctly."
        )
    if active_label != LABEL_COL:
        print(f"  [LABELS] Using fallback label: {active_label}")

    pos_rate = eligible[LABEL_COL].dropna().mean()
    print(f"  [LABELS] {LABEL_COL} positive rate: {pos_rate:.2%}  (n={n_label:,})")

    # -------------------------------------------------------------------------
    # 6. Train
    # -------------------------------------------------------------------------
    print("\n  [TRAIN] Starting HistGradientBoostingClassifier...")
    model, artifact = train_model(
        eligible,
        label_col=LABEL_COL,
        obs_month=OBS_MONTH,
        version=VERSION,
        notes="Jan 2026 observation; sustained label (T+3 AND T+4 AND T+5); "
              "arrear_amnt excluded; group_delinquency_rate added.",
    )

    # -------------------------------------------------------------------------
    # 7. Extended evaluation on full test set
    # -------------------------------------------------------------------------
    print("\n  [EVAL] Extended evaluation...")
    from score001.model import score as score_model
    all_scored = score_model(model, eligible)

    labeled_mask = all_scored[LABEL_COL].notna()
    y_true_all   = all_scored.loc[labeled_mask, LABEL_COL].values.astype(float)
    y_prob_all   = all_scored.loc[labeled_mask, "score001_prob"].values

    prk = precision_recall_at_k(y_true_all, y_prob_all,
                                 ks=[500, 1000, 2000, 5000, 10000])
    print("  [EVAL] Precision@K on full labeled set:")
    for row in prk:
        print(f"    Top-{row['k']:,}: Precision={row['precision_at_k']:.3f}  "
              f"Recall={row['recall_at_k']:.3f}")

    # -------------------------------------------------------------------------
    # 8. Save
    # -------------------------------------------------------------------------
    version_dir = save_model(model, artifact, overwrite=False)

    # Save full evaluation to registry dir
    eval_path = version_dir / "precision_at_k.json"
    eval_path.write_text(json.dumps(prk, indent=2))
    label_audit_path = version_dir / "label_audit.json"
    label_audit_path.write_text(json.dumps(label_audit, indent=2))

    # -------------------------------------------------------------------------
    # 9. Summary
    # -------------------------------------------------------------------------
    print("\n" + "="*70)
    print(f"  TRAINING COMPLETE — version {VERSION}")
    print(f"  Model registry -> {version_dir}")
    print(f"  Test F1      : {artifact.test_metrics.get('f1')}")
    print(f"  Test ROC-AUC : {artifact.test_metrics.get('roc_auc')}")
    print(f"  Test Brier   : {artifact.test_metrics.get('brier')}")
    print(f"  Test Precision: {artifact.test_metrics.get('precision')}")
    print(f"  Test Recall  : {artifact.test_metrics.get('recall')}")
    print("="*70)

    # Existing versions
    versions = list_versions()
    if versions:
        print("\n  Registry versions:")
        for v in versions:
            print(f"    {v['version']}  obs={v['obs_month']}  "
                  f"F1={v['test_f1']}  AUC={v['test_auc']}")


if __name__ == "__main__":
    main()
