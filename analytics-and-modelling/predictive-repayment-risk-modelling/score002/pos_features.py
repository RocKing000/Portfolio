"""POS (Portfolio Outstanding) feature loader for ."""

from __future__ import annotations

import os
from pathlib import Path

import numpy as np
import pandas as pd

POS_DIR = Path(os.environ.get("SCORE002_POS_DIR", "./data/pos"))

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

_BUCKET_ORD: dict[str, int] = {"B0": 0, "B1": 1, "B2": 2, "B3": 3, "B4": 4, "B4+": 5}

_pos_cache: dict[str, pd.DataFrame] = {}


def load_pos_features(month: str) -> pd.DataFrame | None:
    """Return DataFrame [account_no, pos_bucket, pos_npa_flag] for the given month."""
    if month not in POS_MANIFEST:
        return None
    if month in _pos_cache:
        return _pos_cache[month]

    path, sheet = POS_MANIFEST[month]
    print(f"    [POS] Loading {path.name} ...")
    df = pd.read_excel(path, sheet_name=sheet, engine="pyxlsb")

    acct_col = next(
        (c for c in df.columns if c.upper().replace(" ", "") in ("ACCOUNTNO", "ACCTNUMBER", "LOANACCOUNT")),
        None,
    )
    if acct_col is None:
        raise KeyError(f"[POS] Cannot find account number column in {path.name}. Columns: {list(df.columns)}")
    df["account_no"] = df[acct_col].astype(str).str.strip()

    bucket_col = next(
        (c for c in df.columns if c.upper().rstrip() == "BUCKET"),
        None,
    )
    if bucket_col is None:
        raise KeyError(f"[POS] Cannot find BUCKET column in {path.name}. Columns: {list(df.columns)}")
    df["pos_bucket"] = df[bucket_col].map(_BUCKET_ORD)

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
