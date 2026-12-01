"""
POS (Portfolio Outstanding) feature loader for SCORE002.

Loads account-level POS data and derives:
  pos_bucket    — B0=0, B1=1, B2=2, B3=3, B4+=5  (matches demand-file BUCKET_ORD scale)
  pos_npa_flag  — 1 if account is NPA, 0 otherwise
  pos_dpd       — DPD from POS system (second delinquency view, capped at 360)

POS files cover Oct 2025–Aug 2026 (all months including Dec 2025). Months outside this range return None
and HGBC handles the resulting NaN natively.
"""

from __future__ import annotations

import os
from pathlib import Path

import numpy as np
import pandas as pd

# Set SCORE002_POS_DIR to point at your own monthly POS extract directory.
POS_DIR = Path(os.environ.get("SCORE002_POS_DIR", "./data/pos"))

# File names below are placeholders; point each entry at your own monthly POS extract.
POS_MANIFEST: dict[str, tuple[Path, str]] = {
    "2025-10": (POS_DIR / "pos_2025_10.xlsb", "Sheet1"),
    "2025-11": (POS_DIR / "pos_2025_11.xlsb", "Sheet1"),
    "2025-12": (POS_DIR / "pos_2025_12.xlsb", "Sheet1"),
    "2026-01": (POS_DIR / "pos_2026_01.xlsb", "Sheet1"),
    "2026-02": (POS_DIR / "pos_2026_02.xlsb", "Sheet1"),
    "2026-03": (POS_DIR / "pos_2026_03.xlsb", "Sheet1"),
    "2026-04": (POS_DIR / "pos_2026_04.xlsb", "Sheet1"),
    "2026-05": (POS_DIR / "pos_2026_05.xlsb", "Sheet1"),
    "2026-06": (POS_DIR / "pos_2026_06.xlsb", "Sheet1"),
    "2026-07": (POS_DIR / "pos_2026_07.xlsb", "Sheet1"),
    "2026-08": (POS_DIR / "pos_2026_08.xlsb", "Sheet1"),
}

# Matches the bucket ordinal scale used elsewhere in the project (0–5)
_BUCKET_ORD: dict[str, int] = {"B0": 0, "B1": 1, "B2": 2, "B3": 3, "B4": 4, "B4+": 5}

_pos_cache: dict[str, pd.DataFrame] = {}


def load_pos_features(month: str) -> pd.DataFrame | None:
    """
    Return DataFrame [account_no, pos_bucket, pos_npa_flag] for the given month.
    Returns None if no POS file exists for that month (triggers NaN fill in caller).
    """
    if month not in POS_MANIFEST:
        return None
    if month in _pos_cache:
        return _pos_cache[month]

    path, sheet = POS_MANIFEST[month]
    print(f"    [POS] Loading {path.name} ...")
    df = pd.read_excel(path, sheet_name=sheet, engine="pyxlsb")

    # Account column varies month to month across source extracts.
    acct_col = next(
        (c for c in df.columns if c.upper().replace(" ", "") in ("ACCOUNTNO", "ACCTNUMBER", "LOANACCOUNT")),
        None,
    )
    if acct_col is None:
        raise KeyError(f"[POS] Cannot find account number column in {path.name}. Columns: {list(df.columns)}")
    df["account_no"] = df[acct_col].astype(str).str.strip()

    # Bucket column: "BUCKET" in most months; "Bucket" acceptable via case-insensitive match
    bucket_col = next(
        (c for c in df.columns if c.upper().rstrip() == "BUCKET"),
        None,
    )
    if bucket_col is None:
        raise KeyError(f"[POS] Cannot find BUCKET column in {path.name}. Columns: {list(df.columns)}")
    df["pos_bucket"] = df[bucket_col].map(_BUCKET_ORD)

    # NPA column name varies month to month across source extracts.
    npa_col = next(
        (c for c in df.columns if c.upper().rstrip() in ("NPA FLAG", "NPA", "NPA_FLG")),
        None,
    )
    if npa_col:
        df["pos_npa_flag"] = (
            df[npa_col].astype(str).str.strip().str.upper() == "Y"
        ).astype(float)
    else:
        df["pos_npa_flag"] = np.nan

    # POS DPD — second delinquency view from the bank's own POS system
    dpd_col = next(
        (c for c in df.columns if c.upper().rstrip() in ("DPD", "DPD_DAYS", "DAYS PAST DUE")),
        None,
    )
    if dpd_col:
        df["pos_dpd"] = pd.to_numeric(df[dpd_col], errors="coerce").clip(0, 360)
    else:
        df["pos_dpd"] = np.nan

    result = (
        df[["account_no", "pos_bucket", "pos_npa_flag", "pos_dpd"]]
        .drop_duplicates(subset="account_no", keep="last")
        .reset_index(drop=True)
    )

    n_b1plus = int((result["pos_bucket"] > 0).sum())
    print(
        f"    [POS] {len(result):,} accounts loaded | "
        f"B1+: {n_b1plus:,} ({n_b1plus / max(len(result), 1):.1%})"
    )

    _pos_cache[month] = result
    return result
