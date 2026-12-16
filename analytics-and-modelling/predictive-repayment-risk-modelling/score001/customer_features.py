"""Customer demographic features - age and occupation risk group."""

from __future__ import annotations

import os
from pathlib import Path
from typing import Optional

import numpy as np
import pandas as pd

CUSTOMER_FILE = Path(os.environ.get("SCORE001_CUSTOMER_FILE", "./data/customer_details.xlsx"))

OCCUPATION_RISK_MAP: dict[str, int] = {
    "REPAIR AND MAINTENANCE":           3,
    "HOTEL BUSINESS":                   3,
    "IRONING BUSINESS":                 3,
    "TAILORING BUSINESS":               3,
    "SKILLED LABOUR VENTURES":          3,
    "ALLIED ACTIVITIES- POULTRY":       3,
    "OTHER SERVICE UNITS":              2,
    "ALLIED ACTIVITIES- DAIRY":         2,
    "PETTY SHOPS":                      2,
    "TEXTILE BUSINESS":                 2,
    "SEWING MACHINE":                   2,
    "MEDICAL SHOPS":                    2,
    "DIARY":                            1,
    "WORKSHOP":                         1,
    "POULTRY":                          1,
    "BAKERY SHOPS":                     1,
    "CENTERING WORKS":                  1,
    "BAKING UNITS":                     1,
    "ALLIED ACTIVITIES- PIG REARING":   1,
    "CARPENTORY WORKS":                 1,
    "GENERAL STORES":                   1,
    "FISH PROCESSING":                  1,
    "ALLIED ACTIVITIES- GOAT/SHEEP REARING": 1,
    "ALLIED ACTIVITIES- FARM LABOUR":   1,
}

_cache: Optional[pd.DataFrame] = None


def _load_customer_data() -> pd.DataFrame:
    global _cache
    if _cache is not None:
        return _cache

    if not CUSTOMER_FILE.exists():
        return pd.DataFrame(columns=["account_no", "customer_age", "occupation_risk_group"])

    print(f"    [CUST] Loading {CUSTOMER_FILE.name} ...")
    raw = pd.read_excel(CUSTOMER_FILE)
    raw["account_no"]    = raw["Account No"].astype(str).str.strip()
    raw["customer_age"]  = pd.to_numeric(raw["Customer Age"], errors="coerce")

    occ = raw["Customer Occupation/Loan Purpose"].astype(str).str.strip().str.upper()
    raw["occupation_raw"]        = occ
    raw["occupation_risk_group"] = occ.map(OCCUPATION_RISK_MAP).fillna(0).astype(int)

    out = (
        raw[["account_no", "customer_age", "occupation_risk_group", "occupation_raw"]]
        .drop_duplicates(subset=["account_no"], keep="first")
        .reset_index(drop=True)
    )
    n_mapped = (out["occupation_risk_group"] > 0).sum()
    print(
        f"    [CUST] {len(out):,} accounts loaded | "
        f"age coverage: {out['customer_age'].notna().mean():.1%} | "
        f"occ mapped: {n_mapped:,} ({n_mapped/len(out):.1%})"
    )
    _cache = out
    return _cache


def attach_customer_features(df: pd.DataFrame) -> pd.DataFrame:
    """Left-join customer_age and occupation_risk_group onto df by account_no."""
    cust = _load_customer_data()
    if cust.empty:
        df["customer_age"]          = np.nan
        df["occupation_risk_group"] = 0
        return df

    df = df.merge(cust, on="account_no", how="left")
    df["occupation_risk_group"] = df["occupation_risk_group"].fillna(0).astype(int)
    return df
