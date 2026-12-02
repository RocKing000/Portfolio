"""
Synthetic test fixtures. NO real customer data.

All account IDs, names, amounts, and DPD values are fabricated.
"""

from __future__ import annotations

import numpy as np
import pandas as pd
import pytest


# ---------------------------------------------------------------------------
# Synthetic dataframe factory
# ---------------------------------------------------------------------------
def make_snapshot(
    n: int = 500,
    obs_month: str = "2026-01",
    include_nulls: bool = False,
    seed: int = 42,
) -> pd.DataFrame:
    """
    Create a synthetic monthly demand snapshot with canonical column names.

    Parameters
    ----------
    n            : Number of accounts.
    obs_month    : Snapshot month for snapshot_month column.
    include_nulls: If True, introduce 5% null DPD and 10% null disb_date.
    seed         : Random seed.
    """
    rng = np.random.default_rng(seed)

    account_ids = [f"TEST{i:06d}" for i in range(n)]
    group_ids   = [f"GRP{i // 5:04d}" for i in range(n)]  # groups of 5
    branches    = rng.choice(["BR001", "BR002", "BR003", "BR004"], size=n)
    rm_names    = rng.choice(["RM_A", "RM_B", "RM_C"], size=n)

    # DPD: mix of 0 (current) and overdue
    dpd = rng.choice([0, 0, 0, 30, 60, 90, 120, 180], size=n, p=[0.4, 0.1, 0.1, 0.1, 0.1, 0.1, 0.05, 0.05])

    # Buckets corresponding to dpd
    def _dpd_to_bucket(d):
        if d == 0:   return "B0"
        if d <= 30:  return "B1"
        if d <= 60:  return "B2"
        if d <= 90:  return "B3"
        if d <= 120: return "B4"
        return "B4+"

    buckets = [_dpd_to_bucket(d) for d in dpd]

    disb_dates = pd.date_range("2023-01-01", periods=n, freq="D").strftime("%Y-%m-%d").tolist()
    balance    = rng.uniform(5000, 200000, size=n).round(2)
    demand     = rng.uniform(500, 5000, size=n).round(2)
    coll_amt   = demand * rng.uniform(0, 1.2, size=n)
    coll_amt   = coll_amt.round(2)
    int_rate   = rng.uniform(10, 26, size=n).round(2)
    period_m   = rng.choice([12, 18, 24, 36, 48], size=n)

    df = pd.DataFrame({
        "account_no":        account_ids,
        "snapshot_month":    obs_month,
        "borrower_name":     [f"BORROWER_{i}" for i in range(n)],
        "group_id":          group_ids,
        "state":             rng.choice(["KA", "TN", "MH", "AP"], size=n),
        "branch":            branches,
        "rm_name":           rm_names,
        "tm_name":           rng.choice(["TM_X", "TM_Y"], size=n),
        "int_rate":          int_rate,
        "acct_opn_date":     disb_dates,
        "disb_date":         disb_dates,
        "period_months":     period_m,
        "emi_start_date":    disb_dates,
        "emi_end_date":      disb_dates,
        "balance":           balance,
        "demand":            demand,
        "collection_amount": coll_amt,
        "arrear_amnt":       np.nan,    # pre-Jun 2026: uniformly NaN
        "dpd":               dpd.astype(float),
        "bucket":            buckets,
        "bank_bucket":       buckets,
        "npa_flag":          rng.choice(["N", "N", "N", "Y"], size=n),
        "deposit_status":    rng.choice(["Active", "Closed"], size=n),
        "scheduled_date":    disb_dates,
    })

    if include_nulls:
        null_dpd_idx   = rng.choice(n, size=int(n * 0.05), replace=False)
        null_disb_idx  = rng.choice(n, size=int(n * 0.10), replace=False)
        df.loc[null_dpd_idx,  "dpd"]      = np.nan
        df.loc[null_disb_idx, "disb_date"] = np.nan

    return df


def make_panel(
    obs_month: str = "2026-01",
    n_months: int = 6,
    n: int = 500,
    seed: int = 42,
) -> pd.DataFrame:
    """
    Create a multi-month panel for label building.
    By T+3 months, 60% of dpd>0 accounts recover (dpd becomes 0).
    """
    rng = np.random.default_rng(seed)
    obs = make_snapshot(n=n, obs_month=obs_month, seed=seed)
    frames = [obs]
    for h in range(1, n_months + 1):
        snap = obs.copy()
        snap["snapshot_month"] = pd.to_datetime(obs_month) + pd.DateOffset(months=h)
        snap["snapshot_month"] = snap["snapshot_month"].dt.strftime("%Y-%m-%d")
        # Simulate recovery: 60% of overdue accounts clear by T+3
        was_overdue = obs["dpd"] > 0
        recovered = rng.random(n) < 0.6
        snap.loc[was_overdue & recovered, "dpd"] = 0
        frames.append(snap)
    panel = pd.concat(frames, ignore_index=True)
    panel["snapshot_month"] = pd.to_datetime(panel["snapshot_month"])
    return panel


# ---------------------------------------------------------------------------
# Fixtures
# ---------------------------------------------------------------------------
@pytest.fixture
def snap_clean():
    return make_snapshot(n=500, obs_month="2026-01")


@pytest.fixture
def snap_with_nulls():
    return make_snapshot(n=500, obs_month="2026-01", include_nulls=True)


@pytest.fixture
def panel():
    return make_panel(obs_month="2026-01", n_months=6)


@pytest.fixture
def obs_month():
    return pd.Timestamp("2026-01-31")
