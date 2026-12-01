"""
Raw monthly parquet -> clean parquet (proper date types), plus POS extracts and the Sep-2026 file.

  data/parquet/<month>.parquet           raw sheets, date columns partly stored as text   (read only)
  data/parquet_clean/<month>.parquet     same columns, date columns parsed to datetimes
  data/parquet_clean/pos_<month>.parquet POS extract: account_no, pos_bucket, pos_npa_flag, pos_dpd (what load_pos_features returns)

Text date formats found in the source: ISO datetime, 'DD Mon YYYY', Excel serial numbers (5 digits), junk (-> null).
Run via scripts/81_build_store.py.  All logs are aggregate counts only.
"""
from __future__ import annotations

import json
import sys
from datetime import datetime
from multiprocessing import Pool
from pathlib import Path

import pandas as pd
import polars as pl

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from score002.data_store.io_utils import CLEAN_PARQUET_DIR, RAW_PARQUET_DIR, pandas_to_polars  # noqa: E402

DATE_COLS = ["EMI Start Date", "EMI End Date", "ACCT OPN DATE", "DISB_DATE", "TM-APPROVED-Date(GS)"]
MONTHS_RAW = ["2025-10", "2025-11", "2025-12", "2026-01", "2026-02", "2026-03", "2026-04", "2026-05", "2026-06", "2026-07", "2026-08"]
MONTH_SEP = "2026-09"
_EXCEL_EPOCH = datetime(1899, 12, 30)


def _parse_text_dates(col: str) -> pl.Expr:
    s = pl.col(col).cast(pl.Utf8).str.strip_chars()
    iso_dt = s.str.to_datetime("%Y-%m-%d %H:%M:%S", strict=False, time_unit="us")
    iso_d = s.str.to_datetime("%Y-%m-%d", strict=False, time_unit="us")
    dmy_txt = s.str.to_datetime("%d %b %Y", strict=False, time_unit="us")
    dmy_txt2 = s.str.to_datetime("%d-%b-%Y", strict=False, time_unit="us")
    dmy_dash = s.str.to_datetime("%d-%m-%Y", strict=False, time_unit="us")           # day first; seen in TM-APPROVED-Date(GS)
    iso_frac = s.str.to_datetime("%Y-%m-%d %H:%M:%S%.f", strict=False, time_unit="us")
    serial = s.str.extract(r"^(\d{5})(?:\.0+)?$", 1).cast(pl.Int64, strict=False)
    serial_dt = (pl.lit(_EXCEL_EPOCH).cast(pl.Datetime("us")) + pl.duration(days=serial)).cast(pl.Datetime("us"))
    serial_ok = pl.when(serial.is_between(30000, 60000)).then(serial_dt).otherwise(None)
    return pl.coalesce([iso_dt, iso_frac, iso_d, dmy_txt, dmy_txt2, dmy_dash, serial_ok]).alias(col)


def clean_dates(df: pl.DataFrame) -> tuple[pl.DataFrame, dict]:
    """Parse text date columns; return the frame and aggregate counts (parsed, left null although text was present)."""
    rep = {}
    for c in DATE_COLS:
        if c not in df.columns:
            continue
        dt = df[c].dtype
        if dt == pl.Datetime or dt == pl.Date:
            df = df.with_columns(pl.col(c).cast(pl.Datetime("us")))
            rep[c] = dict(kind="already_datetime", nonnull=int(df[c].len() - df[c].null_count()), unparsed=0)
            continue
        before = int(df[c].len() - df[c].null_count())
        df = df.with_columns(_parse_text_dates(c))
        after = int(df[c].len() - df[c].null_count())
        rep[c] = dict(kind="text", nonnull_text=before, parsed=after, unparsed=before - after)
    return df, rep


def convert_month(month: str, overwrite: bool = True) -> dict:
    out = CLEAN_PARQUET_DIR / f"{month}.parquet"
    if out.exists() and not overwrite:
        return dict(month=month, skipped=True)
    src = RAW_PARQUET_DIR / f"{month}.parquet"
    df = pl.read_parquet(src)
    if "obs_month" not in df.columns:
        df = df.with_columns(pl.lit(month).alias("obs_month"))
    df, rep = clean_dates(df)
    CLEAN_PARQUET_DIR.mkdir(parents=True, exist_ok=True)
    df.write_parquet(out)
    return dict(month=month, rows=df.height, cols=df.width, dates=rep)


def convert_excel_month(month: str, overwrite: bool = True) -> dict:
    """Months with no raw parquet (Sep 2026): read the Excel/xlsb Demand sheet once, clean, write."""
    from score002.config import EW_DATA_MANIFEST
    out = CLEAN_PARQUET_DIR / f"{month}.parquet"
    if out.exists() and not overwrite:
        return dict(month=month, skipped=True)
    path = EW_DATA_MANIFEST[month]
    raw = pd.read_excel(path, engine="pyxlsb", sheet_name="Demand") if path.suffix.lower() == ".xlsb" else pd.read_excel(path)
    df = pandas_to_polars(raw)
    df = df.with_columns(pl.lit(month).alias("obs_month"))
    df, rep = clean_dates(df)
    CLEAN_PARQUET_DIR.mkdir(parents=True, exist_ok=True)
    df.write_parquet(out)
    return dict(month=month, rows=df.height, cols=df.width, dates=rep)


def convert_pos(month: str, overwrite: bool = True) -> dict:
    """POS extract exactly as load_pos_features returns it (the loader's own column handling is reused)."""
    from score002.pos_features import POS_MANIFEST, load_pos_features
    out = CLEAN_PARQUET_DIR / f"pos_{month}.parquet"
    if month not in POS_MANIFEST:
        return dict(month=month, pos="no source file")
    if out.exists() and not overwrite:
        return dict(month=month, pos="skipped")
    res = load_pos_features(month)
    CLEAN_PARQUET_DIR.mkdir(parents=True, exist_ok=True)
    pandas_to_polars(res).write_parquet(out)
    return dict(month=month, pos_rows=len(res))


def _job(args):
    kind, month, overwrite = args
    try:
        if kind == "raw":
            return convert_month(month, overwrite)
        if kind == "excel":
            return convert_excel_month(month, overwrite)
        if kind == "pos":
            return convert_pos(month, overwrite)
    except Exception as e:  # report, do not crash the pool
        return dict(month=month, kind=kind, error=f"{type(e).__name__}: {e}")


def convert_all(workers: int = 10, overwrite: bool = True, include_sep: bool = True, include_pos: bool = True) -> list[dict]:
    jobs = [("raw", m, overwrite) for m in MONTHS_RAW]
    if include_sep:
        jobs.append(("excel", MONTH_SEP, overwrite))
    if include_pos:
        jobs += [("pos", m, overwrite) for m in MONTHS_RAW]
    with Pool(min(workers, len(jobs))) as p:
        res = p.map(_job, jobs, chunksize=1)
    CLEAN_PARQUET_DIR.mkdir(parents=True, exist_ok=True)
    (CLEAN_PARQUET_DIR / "_conversion_report.json").write_text(json.dumps(res, indent=1, default=str))
    return res


if __name__ == "__main__":
    for r in convert_all():
        print(r)
