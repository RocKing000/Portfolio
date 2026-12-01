"""
Engineered monthly panel store.

Each month is engineered once from the clean parquet (+ the POS extract) and stored as data/panels/<month>.parquet with
REAL identifiers (this is production data; never copy it out of the project). Training and scoring then read stored frames
only; the raw Excel files are never opened again.

Public API (Track B and the training scripts use these):
    load_panel(month, allow_stale=False)                      -> pandas frame, exactly what panel._load_and_engineer returns
    build_pair_from_store(month_t, month_t1, current_only=True) -> labelled T -> T+1 pair, store only (no Excel fallback)
    build_training_panel_from_store(pairs, current_only=True)   -> stacked pairs, store only
    build_store(months=None, workers=8, with_demographics=False) -> engineer months in parallel and write the store
    store_status()                                             -> {month: 'fresh' | 'stale' | 'missing'}

The store is versioned by a hash of the feature-engineering code; if score001/features.py or config changes, stored months
turn 'stale' and the panel.py hook falls back to the Excel path (with a warning) instead of silently using old features.
Set SCORE002_USE_PANEL_STORE=0 to bypass the store entirely.

Demographics: the 27-feature model does not use customer_age / occupation_risk_group, so by default the customer-details
Excel file is NOT loaded and those two columns are stored as NaN / 0. Pass with_demographics=True to build them.
"""
from __future__ import annotations

import hashlib
import json
import os
import sys
import time
import warnings
from contextlib import contextmanager
from multiprocessing import Pool
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from score002.data_store.io_utils import (CLEAN_PARQUET_DIR, PANEL_DIR, read_parquet_pandas, write_parquet_pandas)  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
_STATE = {"store_only": False, "warned": set()}
_CODE_FILES = [ROOT / "score001" / "features.py", ROOT / "score001" / "config.py"]
SCHEMA_VERSION = "1"          # bump when the stored column conventions change


def code_hash() -> str:
    h = hashlib.sha256(SCHEMA_VERSION.encode())
    for f in _CODE_FILES:
        h.update(f.read_bytes() if f.exists() else b"missing")
    return h.hexdigest()[:16]


def _paths(month: str):
    return PANEL_DIR / f"{month}.parquet", PANEL_DIR / f"{month}.meta.json"


def store_status(months=None) -> dict:
    cur = code_hash(); out = {}
    for m in (months or sorted(p.stem for p in PANEL_DIR.glob("20??-??.parquet"))):
        pq, meta = _paths(m)
        if not pq.exists() or not meta.exists():
            out[m] = "missing"
        else:
            out[m] = "fresh" if json.loads(meta.read_text()).get("code_sha") == cur else "stale"
    return out


# ---------------------------------------------------------------- engineering one month
def engineer_month(month: str, with_demographics: bool = False) -> pd.DataFrame:
    """Same result as panel._load_and_engineer(month) but from the clean parquet and the POS extract (no Excel)."""
    from score001.features import run_feature_engineering
    raw = read_parquet_pandas(CLEAN_PARQUET_DIR / f"{month}.parquet")
    raw = raw.drop(columns=[c for c in ("obs_month",) if c in raw.columns])
    if not with_demographics:
        import score001.customer_features as cf       # make the demographic join a no-op (no Excel read)
        cf._cache = pd.DataFrame(columns=["account_no", "customer_age", "occupation_risk_group"])
    obs_date = pd.Timestamp(month + "-01") + pd.offsets.MonthEnd(0)
    eng = run_feature_engineering(raw, obs_date=obs_date, snap_month=month, validate=False, block_on_critical=False)
    pos_path = CLEAN_PARQUET_DIR / f"pos_{month}.parquet"
    if pos_path.exists():
        eng = eng.merge(read_parquet_pandas(pos_path), on="account_no", how="left")
    else:
        eng["pos_bucket"] = np.nan; eng["pos_npa_flag"] = np.nan; eng["pos_dpd"] = np.nan
    return eng


def _build_one(args):
    month, with_demo = args
    t0 = time.time()
    try:
        eng = engineer_month(month, with_demo)
        PANEL_DIR.mkdir(parents=True, exist_ok=True)
        pq, meta = _paths(month)
        write_parquet_pandas(eng, pq)
        meta.write_text(json.dumps(dict(month=month, rows=int(len(eng)), cols=int(eng.shape[1]), code_sha=code_hash(),
                                        with_demographics=with_demo, pos=(CLEAN_PARQUET_DIR / f"pos_{month}.parquet").exists(),
                                        seconds=round(time.time() - t0, 1))))
        return dict(month=month, rows=int(len(eng)), cols=int(eng.shape[1]), seconds=round(time.time() - t0, 1))
    except Exception as e:
        return dict(month=month, error=f"{type(e).__name__}: {e}")


def build_store(months=None, workers: int = 8, with_demographics: bool = False) -> list[dict]:
    months = months or sorted(p.stem for p in CLEAN_PARQUET_DIR.glob("20??-??.parquet"))
    with Pool(min(workers, len(months))) as p:
        return p.map(_build_one, [(m, with_demographics) for m in months], chunksize=1)


# ---------------------------------------------------------------- reading
def load_panel(month: str, allow_stale: bool = False) -> pd.DataFrame:
    pq, meta = _paths(month)
    if not pq.exists():
        raise FileNotFoundError(f"panel store has no frame for {month}; run scripts/81_build_store.py panels")
    if not allow_stale and meta.exists() and json.loads(meta.read_text()).get("code_sha") != code_hash():
        raise RuntimeError(f"panel store frame for {month} is stale (feature code changed); rebuild with build_store()")
    return read_parquet_pandas(pq)


def try_load_panel(month: str):
    """Used by panel._load_and_engineer. Returns a frame, or None to fall back to the Excel path."""
    if os.environ.get("SCORE002_USE_PANEL_STORE", "1") == "0" and not _STATE["store_only"]:
        return None
    st = store_status([month]).get(month, "missing")
    if st == "fresh":
        return load_panel(month)
    if _STATE["store_only"]:
        raise FileNotFoundError(f"store-only mode: panel for {month} is {st}")
    if st == "stale" and month not in _STATE["warned"]:
        _STATE["warned"].add(month); warnings.warn(f"panel store frame for {month} is stale; falling back to the Excel path")
    return None


@contextmanager
def store_only():
    prev = _STATE["store_only"]; _STATE["store_only"] = True
    try:
        yield
    finally:
        _STATE["store_only"] = prev


def build_pair_from_store(month_t: str, month_t1: str, current_only: bool = True) -> pd.DataFrame:
    """Labelled T -> T+1 pair built only from stored frames (lag months T-1..T-5 included); identical logic to panel.build_pair."""
    from score002 import panel
    with store_only():
        return panel.build_pair(month_t, month_t1, current_only=current_only, _cache={})


def build_training_panel_from_store(pairs, current_only: bool = True) -> pd.DataFrame:
    from score002 import panel
    with store_only():
        return panel.build_training_panel(pairs, current_only=current_only)
