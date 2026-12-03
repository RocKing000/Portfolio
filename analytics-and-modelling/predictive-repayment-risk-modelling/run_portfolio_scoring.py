"""
Portfolio-wide scoring: routes every account to whichever lifecycle stage its current
DPD status already calls for, and combines both stages' output into one table.

  Stage 1, prevention (score002): accounts currently dpd == 0. Predicts whether the
    account misses its very next payment. Risk bands: a calibrated probability
    threshold (High >= 80%, Medium 50-80%, Low below 50%).
  Stage 2, recovery   (score001): accounts currently dpd > 0. Predicts whether the
    account sustains a recovery (dpd == 0 for 3 consecutive months). Risk bands: rank
    based (top 2,000 = High, next 3,000 = Medium, rest = Low), matching this model's
    own validated Precision@K evidence (Top-2,000 ~82% precision, Top-5,000 ~57%). A
    fixed probability threshold does not work here: this model's scores cluster tightly
    near zero (p90 ~0.008 on the Aug 2026 snapshot), since the overwhelming majority of
    already-overdue accounts are not predicted to recover, so a 50%/80% cut would put
    nearly everyone in one band. Ranking still separates real risk, as the Precision@K
    table shows.

These two eligibility filters are exhaustive and mutually exclusive: every account in
the portfolio, at any monthly snapshot, is dpd == 0 or dpd > 0, never both, never
neither. Each stage keeps its own independently trained model and feature engineering;
this script only does the routing and the combining, built entirely from each package's
existing public entry points. No change to either model's internals.

Usage (from the project root, with score001/ and score002/ as sibling packages):
  py run_portfolio_scoring.py --obs-month 2026-08 --outcome-month 2026-09
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent))

SCORE002_VERSION = "0.20.0"
SCORE001_VERSION = "0.2.0"
SCORE001_HIGH_N = 2000
SCORE001_MEDIUM_N = 3000


def score_prevention_stage(obs_month: str, outcome_month: str) -> pd.DataFrame:
    """Stage 1: accounts current today (dpd == 0). Predicts whether they miss next month."""
    import joblib
    from score002.config import EW_REGISTRY_DIR
    from score002.panel import build_pair
    from score002.model import load_model, threshold_tiers

    df = build_pair(obs_month, outcome_month, current_only=True)
    model, artifact = load_model(SCORE002_VERSION)
    # the model returns a raw score; the 80/50 thresholds apply to the calibrated probability, as in run_scoring.py
    calibrator = joblib.load(EW_REGISTRY_DIR / SCORE002_VERSION / "calibration_current.joblib")
    avail = [f for f in artifact.features if f in df.columns]
    df = df.copy()
    df["risk_score"] = calibrator.predict(model.predict_proba(df[avail])[:, 1])
    df["risk_band"] = threshold_tiers(df["risk_score"].values, high=0.80, medium=0.50)
    df["stage"] = "prevention (score002)"
    return df[["account_no", "stage", "risk_score", "risk_band"]]


def _rank_tiers(scores, high_n: int, medium_n: int):
    import numpy as np
    order = np.argsort(-scores, kind="stable")
    tiers = np.full(len(scores), "Low Risk", dtype=object)
    tiers[order[:high_n]] = "High Risk"
    tiers[order[high_n:high_n + medium_n]] = "Medium Risk"
    return tiers


def score_recovery_stage(obs_month: str) -> pd.DataFrame:
    """Stage 2: accounts already overdue (dpd > 0). Predicts sustained recovery."""
    from score001.config import DATA_MANIFEST
    from score001.features import run_feature_engineering
    from score001.model import load_model, score as score_model

    raw = pd.read_excel(DATA_MANIFEST[obs_month])
    obs_date = pd.Timestamp(obs_month + "-01") + pd.offsets.MonthEnd(0)
    eng = run_feature_engineering(
        raw, obs_date=obs_date, snap_month=obs_month,
        validate=False, block_on_critical=False,
    )
    elig = eng[pd.to_numeric(eng["dpd"], errors="coerce") > 0].copy()

    model, artifact = load_model(SCORE001_VERSION)
    scored = score_model(model, elig, features=artifact.feature_names)

    # score001_prob = P(sustained recovery). Flip to a risk score so both stages share
    # the same direction: high risk_score = more likely to need intervention.
    scored["risk_score"] = 1.0 - scored["score001_prob"]
    scored["risk_band"] = _rank_tiers(scored["risk_score"].values, SCORE001_HIGH_N, SCORE001_MEDIUM_N)
    scored["stage"] = "recovery (score001)"
    return scored[["account_no", "stage", "risk_score", "risk_band"]]


def score_portfolio(obs_month: str, outcome_month: str) -> pd.DataFrame:
    prevention = score_prevention_stage(obs_month, outcome_month)
    recovery = score_recovery_stage(obs_month)

    combined = pd.concat([prevention, recovery], ignore_index=True)
    dup = combined["account_no"].astype(str).duplicated()
    assert not dup.any(), (
        f"{int(dup.sum())} accounts were scored by both stages; the dpd routing is "
        f"not exhaustive/exclusive on this snapshot, investigate before trusting this run"
    )
    return combined


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--obs-month", default="2026-08", help="snapshot month, e.g. 2026-08")
    ap.add_argument("--outcome-month", default="2026-09", help="next month, for stage 1's label")
    ap.add_argument("--out", default=None, help="output CSV path (default: ./portfolio_risk_<obs-month>.csv)")
    args = ap.parse_args()

    print(f"Scoring portfolio snapshot {args.obs_month} (stage 1 outcome: {args.outcome_month})")
    out = score_portfolio(args.obs_month, args.outcome_month)

    print(f"\nPortfolio scored: {len(out):,} accounts total")
    print(out["stage"].value_counts().to_string())
    print()
    print(out.groupby("stage")["risk_band"].value_counts().to_string())

    out_path = Path(args.out) if args.out else Path(f"portfolio_risk_{args.obs_month}.csv")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out.to_csv(out_path, index=False)
    print(f"\nWritten: {out_path}")


if __name__ == "__main__":
    main()
