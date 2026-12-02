# SCORE002 v0.20.0: Rolling Validation of the Threshold Bands

**Read this first: the original version of this document overstated the evidence.** Its High/Medium/Low
precision tables (kept below, relabelled "in-sample") fit each cycle's isotonic calibrator on the same
outcome month that the precision was then reported on. A calibrator fit on a month will, by construction,
look well calibrated on that month: an in-sample isotonic fit guarantees that accounts above a calibrated
0.80 average roughly 80 percent or more actual precision on those very rows. Those tables show the bands
are internally consistent. They are not independent evidence of future performance. The out-of-sample
section directly below is.

## Out-of-sample result (model and calibrator both frozen before the test month)

Train, then calibrate on a later month, then test on the month after that, nothing refit:

- cycle 1: model trained on obs Dec to May, calibrator fit on Jun to Jul, tested on obs Jul, outcome Aug
- cycle 2: model trained on obs Jan to Jun (the live model), calibrator fit on Jul to Aug, tested on obs Aug,
  outcome Sep

A third cycle is not possible: it would need an October 2026 outcome, which does not exist yet. Full
numbers: `ROLLING_VALIDATION_OOS.csv`.

Current population (DPD 0):

| Cycle | Base rate | High: n / precision | Medium: n / precision | Low: n / precision |
|---|---|---|---|---|
| 1 (test Jul to Aug) | 3.49% | 112 / 92.9% | 2,211 / 62.4% | 126,166 / 2.4% |
| 2 (test Aug to Sep) | 4.3% | 125 / 79.2% | 1,749 / 63.8% | 120,696 / 3.4% |

Overdue-tracked population (SMA0 to SMA2):

| Cycle | High: n / precision | Medium: n / precision |
|---|---|---|
| 1 | 1,527 / 84.7% | 13,355 / 50.2% |
| 2 | 2,601 / 81.7% | 11,536 / 47.4% |

What this changes:

- **Medium and Low hold up** (Medium 62 to 64 percent, Low 2.4 to 3.4 percent), as do both overdue-tracked
  bands. Those rest on thousands of accounts per band.
- **The Current-population High band is much less stable than the in-sample table suggested.** It ranged from
  94.2 to 95.7 percent in-sample, but out-of-sample it is 92.9 percent in one cycle and 79.2 percent in the
  other, on only 112 and 125 accounts. Treat "High is about 95 percent precise" as unsupported; "High is
  somewhere between roughly 80 and 93 percent on a very small group" is what the data shows.
- **This is still not an untouched final test.** The 0.80 and 0.50 thresholds, and the model recipe itself,
  were chosen while this same data was visible, and `run_training_v020.py` says its test pair is development
  evidence. Two out-of-sample cycles are better evidence than three in-sample ones, not a clean holdout.
- All of this is also measured against the "not paid next month" status label, which is mostly blank status
  records rather than confirmed missed instalments (see `LABEL_QUALITY_NOTE.md`).

Script: `107_oos_band_validation.py` reuses the persisted artifacts in `model_registry/` and refits nothing.

# In-sample band tables (the original analysis, kept for reference)

## Setup

Three models, each the same R1 recipe (27 features, HistGradientBoostingClassifier, no temporal decay),
trained on its own 6 month rolling window, scored on the month right after that window, and checked
against the real outcome in the following month, which that model never saw during training:

- cycle jul: trained on 6 months, scored the next month, checked against July's real outcome
- cycle aug: trained on 6 months, scored the next month, checked against August's real outcome (this is
  the live v0.20.0 model, reused as is)
- cycle sep: trained on 6 months, scored the next month, checked against September's real outcome

Each cycle has its own isotonic calibrator, fit separately for the Current (DPD 0) population and the
Overdue-tracked (bank bucket SMA0, SMA1, SMA2) population. Bands are the same calibrated-threshold policy
used live: High is 80 percent or higher, Medium is 50 to 80 percent for the Current population or
everything below High for the Overdue-tracked population, Low is below 50 percent where a Low band exists.

## Training and calibration are two separate steps, not one

`run_training_v020.py`'s default recipe trains a raw, uncalibrated model and tiers its output by rank
(`config.LEAN_TIERS`), exactly as its own docstring says. That raw model is not what produces the calibrated
High/Medium/Low bands described in this document. A separate step, after training, fits an isotonic
calibrator against a real held-out outcome month for each population (Current and Overdue-tracked), and it
is that calibrator, not the raw model alone, that turns a raw score into the real probability `run_scoring.py`
thresholds against. Concretely, for each cycle in `model_registry/`:

- `model.joblib` is the raw, uncalibrated HistGradientBoostingClassifier from `run_training_v020.py`.
- `calibration_current.joblib` and `calibration_overdue.joblib` (0.20.0 and its 2 rolling cycles only; the
  retired 0.19.0 generation calibrates differently, inside the model object itself) are the separate
  isotonic calibrators described above, fit against real outcomes, not training labels. In the in-sample tables below they were fit on the same month they are reported on.
- `run_scoring.py` loads both and applies `model.predict_proba()` followed by the calibrator's `.predict()`
  to get the real, calibrated probability that the threshold bands above are actually cut on.

All of these files are published in `model_registry/`, so the real artifacts behind every number in this
document, not just a description of them, are available to load and inspect directly.

## Current population, in-sample (DPD 0, the model's own training population)

| Cycle | Base rate | High: n / precision | Medium: n / precision | Low: n / precision |
|---|---|---|---|---|
| jul | 3.57% | 73 / 94.5% | 2,120 / 64.4% | 132,980 / 2.6% |
| aug | 3.49% | 139 / 95.7% | 1,752 / 66.8% | 126,598 / 2.5% |
| sep | 4.30% | 69 / 94.2% | 2,324 / 61.1% | 120,177 / 3.1% |

High band precision holds in a tight 94.2 to 95.7 percent range across all three cycles. Medium holds in a
61.1 to 66.8 percent range. Low stays genuinely low, 2.5 to 3.1 percent, confirming Low is not simply
"everyone we didn't flag" but an actually low-risk group, in all three independently retrained models, not
just the one currently live.

Caveat: the High band is small in absolute terms each month, 69 to 139 accounts. That is expected, since
this is a strict 80 percent calibrated threshold on a population where only 3.5 to 4.5 percent actually
miss a payment, but it also means the High band precision estimate has wider uncertainty than Medium or
Low, which are based on thousands of accounts.

## Overdue-tracked population, in-sample (never in this model's training data, in any cycle)

| Cycle | Base rate | High: n / precision | Medium: n / precision |
|---|---|---|---|
| jul | 47.7% | 1,415 / 84.5% | 14,252 / 44.1% |
| aug | 53.8% | 2,452 / 83.5% | 12,430 / 47.9% |
| sep | 53.7% | 2,051 / 83.3% | 12,086 / 48.7% |

High band precision holds in an 83.3 to 84.5 percent range, Medium in a 44.1 to 48.7 percent range, across
all three cycles. There is no Low band for this population by design: even its lowest-risk third still
misses payment at a rate several times higher than genuine Low risk in the Current population, confirmed
on this same data.

## What this does and does not show

- It shows the in-sample tables above are consistent across three separate training windows. Because each
  calibrator was fit on the month it is reported on, this is a consistency check, not out-of-sample
  evidence; see the out-of-sample section at the top for that.
- It does not show long-run, multi-year stability, since all three cycles sit inside the same roughly
  one-year data history available to this project.
- Population sizes and exact base rates differ slightly cycle to cycle because the underlying portfolio
  itself changes size and composition month to month; this is expected and is why aggregate rates, not raw
  counts, are the comparable figure across cycles.
