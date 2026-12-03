# SCORE001 (Recovery): A Genuine Forward-Month Validation

`score001/model.py`'s published train/cal/test split is a deterministic account-hash split *within* a
single observation month (January 2026). That is a real held-out test — no row in the test set was used
for training or calibration — but every row in it still comes from the same month the model was trained
on. It is not evidence that the model's ranking still works on a month it has never seen at all.

This check closes that specific gap, directly, using only real data already on disk. It does not replace
the published same-month test; it adds a second, independent piece of evidence on top of it.

## Setup

- Model: the published recovery model, version `0.1.0` (re-run on the current `0.2.0`, which drops six redundant missing-value flags: per-account predictions identical, so every number below holds for both), trained once on the January 2026 observation
  month. Not retrained, not touched, in any way for this check.
- Scored month: April 2026 — three months after the training month, never seen by the model during
  training or calibration.
- Population: the `dpd > 0` accounts at the April 2026 snapshot (92,280 of 235,693 accounts), exactly the
  population this stage is defined over.
- Ground truth: `score001.labels.build_label_coll_sustained`, the project's own existing sustained-recovery
  label logic (`dpd == 0` at month T+3 **and** it stays that way through T+4 and T+5), using the real July,
  August, and September 2026 demand files. 89,899 of the 92,280 April accounts had matured outcomes by
  September; the rest are still open and excluded, not counted either way.
- Script: `experiments/score002_optimization/scripts/106_recovery_forward_validation.py` (not published,
  consistent with this project's existing convention of publishing evaluation *results*, not every
  evaluation-generating script).

## Result

| | Same-month test (published) | Forward 3-month check (this document) |
|---|---|---|
| Observation month | Jan 2026 | Apr 2026 |
| n | 13,608 | 89,899 |
| Positive rate | 4.17% | 0.29% |
| ROC-AUC | 0.9487 | 0.8213 |
| Average precision | 0.6439 | 0.0131 |
| Precision @ fixed 0.5 threshold | 0.7339 | 0.0667 |
| Recall @ fixed 0.5 threshold | 0.6408 | 0.0078 |

Full numbers: `recovery_forward_validation.json` (this check's raw output) and
`RECOVERY_FORWARD_VALIDATION.csv` alongside this file.

## Reading this honestly

Two things moved at once, and they explain the result differently:

**The forward month's own recovery rate (0.29%) is far lower than the training month's (4.17%) — about
a 14x drop.** This is not a labelling artifact; it was computed with the exact same label function the
model was trained against. It is a real fact about this portfolio: of the accounts that are `dpd > 0` in
April, very few go on to recover and *stay* recovered for three straight months by September.

**That base-rate shift, not a ranking failure, is why precision and recall collapse at the fixed 0.5
threshold.** The model's probabilities were calibrated against a population where recovery is a few
percent; given a population where it is a few tenths of a percent, almost nothing clears 0.5, so recall at
that fixed cut falls to under 1%. This is the same threshold-vs-base-rate mismatch this project has run
into before, now showing up forward in time instead of across subgroups.

**The AUC is the more honest number to read here, and it does hold up, partially:** 0.8213 forward vs
0.9487 same-month. That is real degradation — a model scoring a month it never saw should be expected to
rank worse than one scoring account-level noise within its own training month — but 0.82 is still well
above the 0.50 a model with no remaining forward signal would produce. The model's *ranking* of who is more
likely to recover is still informative three months out; its *fixed probability threshold* is not.

**Rank-based cuts, not a fixed threshold, are where the forward signal actually shows up:**

| Top-K accounts by score | Positives captured (of 258) | Recall@K | Precision@K | Lift over random (0.29%) |
|---|---|---|---|---|
| 500 | 8 | 3.10% | 1.60% | 5.5x |
| 1,000 | 15 | 5.81% | 1.50% | 5.2x |
| 2,000 | 34 | 13.18% | 1.70% | 5.9x |
| 3,000 | 50 | 19.38% | 1.67% | 5.8x |
| 5,000 | 88 | 34.11% | 1.76% | 6.1x |

At every cut tested, precision sits at roughly 5–6x the forward month's own base rate — the model is
genuinely finding accounts that are more likely to recover than a random pick from the same population,
three months after it last saw any training data. This supports ranking over a fixed probability cut for this stage, which is why
`run_portfolio_scoring.py` tiers recovery by rank (`SCORE001_HIGH_N=2000`, `SCORE001_MEDIUM_N=3000`).

## Direction matters: this evaluates the wrong end of the ranking for the tier the orchestrator emits

The table above ranks accounts by *recovery* probability and asks how many true recoveries are in the top
K. But the orchestrator's `risk_score` is `1 - recovery_probability`, so its High tier is the **bottom** K
by recovery probability, the accounts least likely to recover. This check does not evaluate that tier, and
it cannot do so usefully: 99.71 percent of this forward cohort does not recover anyway, so any bottom-K
cut has non-recovery precision of at most 100 percent, a lift of at most about 1.003 over the base rate.
It would look nearly perfect and show almost no signal.

What the forward evidence does support is the top end: the model finds the small group that is roughly 5 to
6 times more likely than average to recover and stay recovered. Whether that group is the one to prioritise
(accounts a collection effort can realistically cure) or the opposite group is the one to escalate
(accounts unlikely to cure) is a use-case decision this project has not pinned down. The evaluation should
be built to match whichever use is chosen; a non-recovery target with a more informative base rate, or a
severity-weighted outcome, would be needed to evaluate the escalation use.

## What this does and doesn't establish

This is **one** forward-month check against the existing, already-trained model — not a retrained rolling
cycle the way score002's three independently-retrained cycles are (see `ROLLING_VALIDATION.md`). It shows
the model's ranking ability partially survives three months forward and explains, with real numbers, why
a rank-based deployment is the right choice for this stage. It does not establish that performance is
stable across many such months, and it does not retrain or recalibrate the model. A genuinely equivalent
claim to score002's rolling validation would require retraining recovery models on rolling windows the same
way, which is future work, not something this check does.
