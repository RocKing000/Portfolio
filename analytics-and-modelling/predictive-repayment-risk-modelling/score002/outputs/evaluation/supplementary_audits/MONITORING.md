# SCORE002: Production Monitoring

`score002/monitoring.py` is new code, added to this project specifically to close a real gap: `config.py`
has defined `EW_PSI_ALERT` and `EW_PSI_WARNING` thresholds since early in this project, but nothing ever
computed a PSI value or used them. This module makes them real.

## Where this comes from

The pattern (population stability index, KS drift on the score distribution, a distribution summary, a
monitoring report) is not invented here: it already exists, built and tested, in `score001/monitoring.py`,
but was never applied to score002 or published before this. This module adapts that proven pattern to
score002's own feature list and thresholds, rather than designing monitoring from scratch.

Two pieces are genuinely new, beyond what score001's version has:

- **Calibration degradation**: compares a fitted isotonic calibrator's predicted probability for a new
  month against that month's own realized outcome rate, bucketed by predicted-probability decile. This
  generalizes what `ROLLING_VALIDATION.md` did by hand, one cycle at a time, into a reusable, repeatable
  check for any future month.
- **Retrain/rollback decision logic**: `retrain_decision()` turns PSI, KS drift, and calibration signals
  into one of "retrain," "rollback," or "ok." This is decision logic only, not an automated trigger: nothing
  in this module calls a scheduler or starts a real retraining job, since there is no real deployment here
  to attach that to. A real deployment would call it once a month and route the result to whoever owns that
  decision. Rollback takes priority over retrain: a live calibration alert means the model's own current
  scores are off, which is a more urgent signal than the input population having drifted.

## Verified against real data, not just synthetic tests

Checked PSI between two real, consecutive months (Jul 2026 observation features vs Aug 2026): 2 of 27
features landed at WARNING level (`branch_relative_payment_ratio` at 0.167, `branch_nongroup_delinquency_rate`
at 0.106), none at ALERT. That is a plausible, real result for two adjacent months of the same portfolio,
not a degenerate all-zero or all-alert output, which is the kind of sanity check a purely synthetic test
suite cannot give on its own.

Two real bugs were caught and fixed while building the test suite for this module, not just asserted
against: a numpy boolean identity trap (`np.True_ is True` evaluates to `False`, despite the two being
equal, so KS-drift alerts were checked with a truthy comparison instead), and a degenerate-bins case where a
calibrator returning a near-constant prediction collapsed the calibration-gap check's percentile bins down
to nothing, silently skipping the check instead of catching the miscalibration it was meant to catch.
