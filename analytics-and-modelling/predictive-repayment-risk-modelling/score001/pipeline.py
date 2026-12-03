"""
Full orchestration pipeline for SCORE001.

Modes:
  train  — Build labels, run feature engineering, train model, save to registry
  score  — Load model, run feature engineering, apply policy, output scored list
  eval   — Load model + actuals, compute evaluation metrics, produce report

Usage
-----
  python -m score001.pipeline train --obs-month 2026-01 --version 0.2.0
  python -m score001.pipeline score --version 0.2.0 --snap-month 2026-08
  python -m score001.pipeline eval  --version 0.2.0 --snap-month 2026-08

All account-level output goes to: data/output/<version>/<snap-month>/
No PII is written to logs or the console.
"""

from __future__ import annotations

import argparse
import json
import sys
from datetime import datetime, timezone
from pathlib import Path

import pandas as pd
import numpy as np

from .config import DATA_ROOT, REGISTRY_DIR, DATA_MANIFEST
from .features import run_feature_engineering, build_feature_matrix
from .labels import build_all_labels
from .model import train as train_model, score as score_model, save_model, load_model
from .constraints import PolicyEngine
from .evaluation import evaluate_model
from .monitoring import run_monitoring
from .validation import assert_no_future_leakage, SafeModeError


OUTPUT_DIR = Path("data") / "output"


# ---------------------------------------------------------------------------
# Data loading
# ---------------------------------------------------------------------------
def _load_demand_file(snap_month: str) -> pd.DataFrame:
    """Load raw demand Excel for a given YYYY-MM month using the data manifest."""
    if snap_month not in DATA_MANIFEST:
        raise FileNotFoundError(
            f"No manifest entry for {snap_month}. "
            f"Available months: {sorted(DATA_MANIFEST.keys())}"
        )
    path = DATA_MANIFEST[snap_month]
    if not path.exists():
        raise FileNotFoundError(f"Manifest entry exists but file not found: {path}")
    ext = path.suffix.lower()
    if ext == ".xlsb":
        try:
            import pyxlsb
            return pd.read_excel(path, engine="pyxlsb")
        except ImportError:
            raise ImportError("pip install pyxlsb to read .xlsb files")
    return pd.read_excel(path)


def _build_panel(months: list[str]) -> pd.DataFrame:
    """Load and stack multiple monthly demand files into a panel."""
    frames = []
    for m in months:
        try:
            df = _load_demand_file(m)
            df["snapshot_month"] = pd.to_datetime(m)
            frames.append(df)
            print(f"  [DATA] Loaded {m}: {len(df):,} rows")
        except FileNotFoundError as e:
            print(f"  [DATA] WARNING: {e}")
    if not frames:
        raise SafeModeError("No panel data loaded. Check DATA_ROOT and month list.")
    panel = pd.concat(frames, ignore_index=True)
    panel["snapshot_month"] = pd.to_datetime(panel["snapshot_month"])
    return panel


# ---------------------------------------------------------------------------
# Train mode
# ---------------------------------------------------------------------------
def run_train(
    obs_month: str = "2026-01",
    version: str   = "0.2.0",
    label_col: str = "label_coll_sustained",
    notes: str     = "",
    overwrite: bool = False,
) -> None:
    """
    Full training run.

    Observation: obs_month (Jan 2026)
    Label outcome months: T+3 (Apr), T+4 (May), T+5 (Jun) for sustained label
    """
    print(f"\n{'='*60}")
    print(f"  SCORE001 TRAINING  obs={obs_month}  version={version}")
    print(f"{'='*60}")

    # Months needed for labels
    obs_dt = pd.to_datetime(obs_month)
    panel_months = [obs_month] + [
        (obs_dt + pd.DateOffset(months=h)).strftime("%Y-%m")
        for h in range(1, 6)
    ]

    panel = _build_panel(panel_months)

    # Observation snapshot
    obs_df = panel[panel["snapshot_month"] == pd.to_datetime(obs_month)].copy()
    print(f"  [TRAIN] Observation snapshot: {len(obs_df):,} rows")

    # Feature engineering
    obs_date = pd.Timestamp(obs_dt.year, obs_dt.month, 1) + pd.offsets.MonthEnd(0)
    obs_eng  = run_feature_engineering(obs_df, obs_date, snap_month=obs_month,
                                       validate=True, block_on_critical=True)

    # Temporal leakage check
    outcome_month = (obs_dt + pd.DateOffset(months=3)).strftime("%Y-%m")
    out_df = panel[panel["snapshot_month"] == pd.to_datetime(outcome_month)].copy()
    assert_no_future_leakage(obs_df, out_df, obs_month, outcome_month)

    # Build labels
    print("  [LABELS] Building all labels...")
    obs_eng = build_all_labels(obs_eng, panel, obs_dt)
    label_report = {}
    for lc in ["label_coll", "label_coll_sustained", "label_ew_3m", "label_ew_6m"]:
        if lc in obs_eng.columns:
            n = int(obs_eng[lc].notna().sum())
            rate = round(float(obs_eng[lc].dropna().mean()), 4) if n > 0 else None
            label_report[lc] = {"n": n, "positive_rate": rate}
    print(f"  [LABELS] Report: {json.dumps(label_report, indent=2)}")

    # Train
    model, artifact = train_model(
        obs_eng,
        label_col=label_col,
        obs_month=obs_month,
        version=version,
        notes=notes,
    )

    # Save
    version_dir = save_model(model, artifact, overwrite=overwrite)
    print(f"\n  DONE. Model saved -> {version_dir}")
    print(f"  Test F1={artifact.test_metrics.get('f1')}  "
          f"ROC-AUC={artifact.test_metrics.get('roc_auc')}  "
          f"Brier={artifact.test_metrics.get('brier')}")


# ---------------------------------------------------------------------------
# Score mode
# ---------------------------------------------------------------------------
def run_score(
    version: str,
    snap_month: str,
    output_dir: Path | None = None,
    apply_policy: bool = True,
) -> pd.DataFrame:
    """
    Score one monthly batch. Applies policy layer. Outputs to output_dir.

    Does NOT print account-level PII to console.
    """
    print(f"\n{'='*60}")
    print(f"  SCORE001 SCORING  version={version}  snap={snap_month}")
    print(f"{'='*60}")

    model, artifact = load_model(version)
    snap_df = _load_demand_file(snap_month)

    obs_dt   = pd.to_datetime(snap_month)
    obs_date = pd.Timestamp(obs_dt.year, obs_dt.month, 1) + pd.offsets.MonthEnd(0)

    scored_df = run_feature_engineering(snap_df, obs_date, snap_month=snap_month,
                                        validate=True, block_on_critical=True)
    scored_df = score_model(model, scored_df, features=artifact.feature_names)

    if apply_policy:
        engine    = PolicyEngine()
        scored_df = engine.evaluate_batch(scored_df)

    # Write output — no borrower names in the output path
    out = output_dir or (OUTPUT_DIR / version / snap_month)
    out.mkdir(parents=True, exist_ok=True)

    # Collections list: eligible accounts ranked by score
    cols_out = ["account_no", "score001_prob", "score001_rank",
                "eligible", "intervention_action", "reason_code",
                "dpd", "branch", "state", "group_id"]
    cols_out = [c for c in cols_out if c in scored_df.columns]
    scored_df[cols_out].to_csv(out / "scored_accounts.csv", index=False)
    print(f"  [SCORE] Output written -> {out / 'scored_accounts.csv'}")

    # Distribution summary (no PII)
    dist = {
        "snap_month": snap_month,
        "version":    version,
        "n_accounts": len(scored_df),
        "score_mean": round(float(scored_df["score001_prob"].mean()), 4),
        "score_p50":  round(float(scored_df["score001_prob"].median()), 4),
        "score_p90":  round(float(scored_df["score001_prob"].quantile(0.9)), 4),
    }
    if "eligible" in scored_df.columns:
        dist["n_eligible"] = int(scored_df["eligible"].sum())
        dist["n_blocked"]  = int((~scored_df["eligible"]).sum())
    (out / "score_summary.json").write_text(json.dumps(dist, indent=2))
    print(f"  [SCORE] Summary: {json.dumps(dist)}")
    return scored_df


# ---------------------------------------------------------------------------
# Eval mode
# ---------------------------------------------------------------------------
def run_eval(
    version: str,
    snap_month: str,
    actuals_path: Path | None = None,
    output_dir: Path | None  = None,
) -> dict:
    """
    Evaluate model on a completed batch.
    Requires actuals file (account_no, paid_label).

    Returns evaluation report dict. Saves to output_dir.
    """
    print(f"\n{'='*60}")
    print(f"  SCORE001 EVALUATION  version={version}  snap={snap_month}")
    print(f"{'='*60}")

    out = output_dir or (OUTPUT_DIR / version / snap_month)
    scored_path = out / "scored_accounts.csv"
    if not scored_path.exists():
        raise FileNotFoundError(
            f"No scored output found at {scored_path}. Run score mode first."
        )

    scored = pd.read_csv(scored_path)
    if actuals_path is None:
        print("  [EVAL] No actuals provided. Skipping metric computation.")
        return {}

    actuals = pd.read_csv(actuals_path)
    merged  = scored.merge(actuals[["account_no", "paid_label"]], on="account_no", how="inner")

    y_true  = merged["paid_label"].values.astype(float)
    y_prob  = merged["score001_prob"].values
    y_pred  = (y_prob >= 0.5).astype(int)

    report = evaluate_model(y_true, y_prob, threshold=0.5, label=f"{version}/{snap_month}")
    (out / "eval_report.json").write_text(json.dumps(report, indent=2, default=str))
    print(f"  [EVAL] F1={report['metrics']['f1']}  "
          f"Precision={report['metrics']['precision']}  "
          f"Recall={report['metrics']['recall']}")
    return report


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------
def _cli():
    parser = argparse.ArgumentParser(description="SCORE001 pipeline")
    sub = parser.add_subparsers(dest="mode")

    t = sub.add_parser("train")
    t.add_argument("--obs-month",  default="2026-01")
    t.add_argument("--version",    default="0.2.0")
    t.add_argument("--label-col",  default="label_coll_sustained")
    t.add_argument("--notes",      default="")
    t.add_argument("--overwrite",  action="store_true")

    s = sub.add_parser("score")
    s.add_argument("--version",    required=True)
    s.add_argument("--snap-month", required=True)
    s.add_argument("--no-policy",  action="store_true")

    e = sub.add_parser("eval")
    e.add_argument("--version",    required=True)
    e.add_argument("--snap-month", required=True)
    e.add_argument("--actuals",    default=None)

    args = parser.parse_args()

    if args.mode == "train":
        run_train(obs_month=args.obs_month, version=args.version,
                  label_col=args.label_col, notes=args.notes, overwrite=args.overwrite)
    elif args.mode == "score":
        run_score(version=args.version, snap_month=args.snap_month,
                  apply_policy=not args.no_policy)
    elif args.mode == "eval":
        run_eval(version=args.version, snap_month=args.snap_month,
                 actuals_path=Path(args.actuals) if args.actuals else None)
    else:
        parser.print_help()
        sys.exit(1)


if __name__ == "__main__":
    _cli()
