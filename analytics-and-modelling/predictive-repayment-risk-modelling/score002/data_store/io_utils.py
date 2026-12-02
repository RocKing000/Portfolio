"""
Parquet I/O helpers that use polars only (pyarrow is not usable with the installed numpy 2).

pandas -> polars and polars -> pandas conversions are done column by column without pyarrow.
"""
from __future__ import annotations

from pathlib import Path

import numpy as np
import pandas as pd
import polars as pl

ROOT = Path(__file__).resolve().parents[2]
RAW_PARQUET_DIR = ROOT / "data" / "parquet"          # original conversion (read only, never modified)
CLEAN_PARQUET_DIR = ROOT / "data" / "parquet_clean"  # cleaned raw monthly sheets and POS extracts
PANEL_DIR = ROOT / "data" / "panels"                 # engineered monthly frames (real identifiers; production data)


def pandas_to_polars(df: pd.DataFrame) -> pl.DataFrame:
    cols = {}
    for c in df.columns:
        s = df[c]
        if pd.api.types.is_bool_dtype(s) and s.dtype == bool:
            cols[c] = pl.Series(c, s.to_numpy(), dtype=pl.Boolean)
        elif pd.api.types.is_datetime64_any_dtype(s):
            cols[c] = pl.Series(c, s.astype("datetime64[us]").to_numpy(), dtype=pl.Datetime("us"))
        elif pd.api.types.is_numeric_dtype(s):
            if pd.api.types.is_integer_dtype(s) and s.dtype.kind in "iu":
                cols[c] = pl.Series(c, s.to_numpy())
            else:
                cols[c] = pl.Series(c, s.astype("float64").to_numpy(), dtype=pl.Float64, nan_to_null=False)
        else:
            vals = [None if (v is None or (isinstance(v, float) and np.isnan(v)) or v is pd.NA or v is pd.NaT) else str(v) for v in s.tolist()]
            cols[c] = pl.Series(c, vals, dtype=pl.Utf8)
    return pl.DataFrame(cols)


def polars_to_pandas(df: pl.DataFrame) -> pd.DataFrame:
    data = {}
    for c in df.columns:
        s = df[c]
        dt = s.dtype
        if dt == pl.Boolean:
            data[c] = s.to_list() if s.null_count() else s.to_numpy()
        elif dt.is_numeric():
            data[c] = s.to_numpy()                     # nulls become NaN (ints with nulls become float)
        elif dt == pl.Datetime or dt == pl.Date:
            data[c] = pd.to_datetime(s.to_list()) if s.null_count() else s.to_numpy()
        else:
            data[c] = s.to_list()
    return pd.DataFrame(data)


def read_parquet_pandas(path) -> pd.DataFrame:
    return polars_to_pandas(pl.read_parquet(path))


def write_parquet_pandas(df: pd.DataFrame, path) -> None:
    path = Path(path); path.parent.mkdir(parents=True, exist_ok=True)
    pandas_to_polars(df).write_parquet(path)
