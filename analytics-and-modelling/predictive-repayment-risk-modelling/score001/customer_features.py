"""
Customer demographic features — age and occupation risk group.

Loaded once and cached. Joined onto the feature panel by account_no.
Source: customer details file with Age and Occupation columns.

occupation_risk_group encoding (empirically derived from Sep 2026 default rates):
  1 = Low risk   — stable, regular income businesses (dairy, tailoring, general stores)
  2 = Medium risk — semi-regular / cash businesses
  3 = High risk  — irregular income / labour / construction
  0 = Unknown    — occupation not in mapping (NaN-safe; HGBC handles 0 as valid ordinal)
"""

from __future__ import annotations

import os
from pathlib import Path
from typing import Optional

import numpy as np
import pandas as pd

# Set SCORE001_CUSTOMER_FILE to point at your own customer-details extract.
CUSTOMER_FILE = Path(os.environ.get("SCORE001_CUSTOMER_FILE", "./data/customer_details.xlsx"))

# Occupation → risk group (1=low, 2=medium, 3=high)
# Groupings derived from Sep 2026 empirical default rates:
#   Low  (<4% DR): stable recurring income — dairy, tailoring, general stores, allied dairy
#   Medium (4-6% DR): semi-regular cash businesses — workshop, petty shops, hotel, baking, repair
#   High (>6% DR): irregular income, labour, construction, seasonal — skilled labour, centering, poultry
OCCUPATION_RISK_MAP: dict[str, int] = {
    # High risk — lift > 1.05 in Sep 2026 actuals
    "REPAIR AND MAINTENANCE":           3,
    "HOTEL BUSINESS":                   3,
    "IRONING BUSINESS":                 3,
    "TAILORING BUSINESS":               3,
    "SKILLED LABOUR VENTURES":          3,
    "ALLIED ACTIVITIES- POULTRY":       3,
    # Medium risk — lift 0.95–1.05
    "OTHER SERVICE UNITS":              2,
    "ALLIED ACTIVITIES- DAIRY":         2,
    "PETTY SHOPS":                      2,
    "TEXTILE BUSINESS":                 2,
    "SEWING MACHINE":                   2,
    "MEDICAL SHOPS":                    2,
    # Low risk — lift < 0.95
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

    # Deduplicate: keep first occurrence per account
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
    """
    Left-join customer_age and occupation_risk_group onto df by account_no.
    Accounts not in the customer file receive NaN / 0 (handled by HGBC natively).
    """
    cust = _load_customer_data()
    if cust.empty:
        df["customer_age"]          = np.nan
        df["occupation_risk_group"] = 0
        return df

    df = df.merge(cust, on="account_no", how="left")
    # Accounts not in customer file: age → NaN, risk group → 0 (unknown), raw occ → NaN
    df["occupation_risk_group"] = df["occupation_risk_group"].fillna(0).astype(int)
    return df
