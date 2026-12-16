"""Regression tests: monthly files with different header spellings, and blank dpd in outcome months."""
import numpy as np
import pandas as pd
import pytest

from score001.features import stack_months
from score001.labels import build_label_coll_sustained


def month(m, header, dpd):
    return pd.DataFrame({"ACCOUNT NO": ["a", "b", "c"], header: dpd, "snapshot_month": pd.to_datetime(m)})


def test_header_spelling_does_not_blank_a_month():
    panel = stack_months([month("2026-03", "DPD", [0, 5, 9]), month("2026-04", "Dpd", [0, 5, 9])])
    assert panel["dpd"].isna().sum() == 0


def test_month_with_blank_dpd_column_is_rejected():
    with pytest.raises(ValueError):
        stack_months([month("2026-04", "DPD", [np.nan, np.nan, np.nan])])


def test_blank_dpd_is_unknown_not_recovered():
    obs = pd.DataFrame({"account_no": ["a", "b", "c"]})
    panel = pd.concat([
        pd.DataFrame({"account_no": ["a", "b", "c"], "dpd": d, "snapshot_month": pd.to_datetime(m)})
        for m, d in (("2026-04", [0, np.nan, np.nan]), ("2026-05", [0, 0, 7]), ("2026-06", [0, 0, 0]))
    ])
    y = build_label_coll_sustained(obs, panel, pd.to_datetime("2026-01"))["label_coll_sustained"]
    assert y.iloc[0] == 1
    assert pd.isna(y.iloc[1])
    assert y.iloc[2] == 0
