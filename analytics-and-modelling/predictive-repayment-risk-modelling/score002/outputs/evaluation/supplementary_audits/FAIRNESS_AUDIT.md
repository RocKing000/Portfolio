# SCORE002: Subgroup and Fairness Audit

This work exists for two model generations now: an earlier audit from this project that was never
published alongside the other evaluation artifacts, and a fresh run against the live model (v0.20.0),
added specifically to supersede that gap. Both are included, so the before/after comparison is real, not
just asserted.

State names below are replaced with generic labels (State 1, State 2, and so on, ordered by population
share) since the relative calibration pattern across geography is the point, not which named state it is.
The demographic profile's most granular sheet, a free-text list of specific occupations per risk tier, is
left out of this publication entirely: the risk-group-level breakdown below (High, Medium, Low occupation
risk) already carries the same fairness signal without naming individual trades.

## Current generation: v0.20.0 (scored Aug 2026, checked against Sep 2026 actuals)

Full bucket-level numbers are in `FAIRNESS_BIAS_AUDIT_V020.csv`. Same 6 dimensions as the historical audit
below, but "flagged" here means v0.20.0's own real deployed decision rule, the calibrated High or Medium
band (not the historical audit's fixed top-2,000 rank cut, which is a different policy than what is
actually live). 122,570 accounts matched to Sep actuals, 4.30% overall default rate, 1,874 flagged
High+Medium, overall FPR 0.56%.

Same broad pattern as the earlier generation: calibration ratio sits in a 0.2 to 0.4 range across nearly
every state, loan-age quartile, balance quartile, tenure bucket, group size, and branch-quality quartile,
meaning v0.20.0 also under-flags fairly uniformly rather than singling out one segment, the reassuring
direction for a fairness check. Two segments crossed the high-FPR line this time (State 4 at 2.4x overall,
and the stressed branch-quality quartile at 2.0x overall), versus one in the earlier generation (a
borrower-group-size segment, which does not reappear here). Neither pattern points at a demographic or
geographic group being unfairly targeted; both are closer to "this model is conservative almost everywhere,"
with the specific segment that trips the FPR check moving between model generations rather than persisting.

Bias flags raised by this run (state names relabeled):

```
[HIGH FPR]   State=State 4: FPR=0.013 (2.4x overall)
[UNDER-FLAG] State=State 3: flagging 0.2x its actual default rate
[UNDER-FLAG] State=State 2: flagging 0.2x its actual default rate
[UNDER-FLAG] State=State 10 (duplicate casing of State 1 in source): flagging 0.4x its actual default rate
[UNDER-FLAG] State=State 6: flagging 0.3x its actual default rate
[UNDER-FLAG] State=State 7: flagging 0.4x its actual default rate
[UNDER-FLAG] Loan Age Quartile=Q4 (old): flagging 0.4x its actual default rate
[UNDER-FLAG] Loan Age Quartile=Q3: flagging 0.3x its actual default rate
[UNDER-FLAG] Loan Age Quartile=Q2: flagging 0.3x its actual default rate
[UNDER-FLAG] Loan Age Quartile=Q1 (new): flagging 0.4x its actual default rate
[UNDER-FLAG] Balance Quartile=Q1 (small): flagging 0.4x its actual default rate
[UNDER-FLAG] Balance Quartile=Q2: flagging 0.3x its actual default rate
[UNDER-FLAG] Balance Quartile=Q3: flagging 0.4x its actual default rate
[UNDER-FLAG] Balance Quartile=Q4 (large): flagging 0.4x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=25.0: flagging 0.4x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=24.0: flagging 0.4x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=4.0: flagging 0.0x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=5.0: flagging 0.0x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=10.0: flagging 0.0x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=2.0: flagging 0.0x its actual default rate
[UNDER-FLAG] Loan Tenure (months)=8.0: flagging 0.0x its actual default rate
[UNDER-FLAG] Group Size=8+: flagging 0.4x its actual default rate
[UNDER-FLAG] Group Size=6-7: flagging 0.3x its actual default rate
[UNDER-FLAG] Group Size=4-5: flagging 0.4x its actual default rate
[UNDER-FLAG] Branch Overdue Rate Quartile=Q4 (stressed): flagging 0.3x its actual default rate
[HIGH FPR]   Branch Overdue Rate Quartile=Q4 (stressed): FPR=0.011 (2.0x overall)
[UNDER-FLAG] Branch Overdue Rate Quartile=Q3: flagging 0.3x its actual default rate
```

## Earlier generation, kept for comparison: v0.8.5/v0.8.6 (scored Aug 2026, checked against Sep 2026 actuals)

This is the original audit from this project, run against an older model, superseded by the v0.20.0 run
above as the current-state result. Kept here rather than discarded, so the before/after is verifiable.

Full bucket-level numbers are in `FAIRNESS_BIAS_AUDIT.csv`. Six dimensions were checked: state, loan age
quartile, balance quartile, loan tenure, borrower group size, and branch overdue-rate quartile. Per bucket:
population size, actual default rate, how many were flagged by the model, the model's predicted rate, a
calibration ratio (predicted divided by actual), precision, false positive rate, and how concentrated the
flagged accounts are relative to the bucket's population share.

The main finding: this model version **under-flags almost every bucket, by a broadly similar amount**. The
calibration ratio sits in a 0.2 to 0.5 range across nearly all states, loan-age quartiles, balance quartiles,
and branch-quality quartiles, meaning the flagged share was consistently well below the bucket's real default
rate everywhere checked, not concentrated in one particular group. That pattern (uniform under-flagging
rather than one segment being singled out) is the reassuring direction for a fairness check, though it also
means this older model version was leaving real risk uncaught across the board, which the later calibrated
v0.20.0 approach addresses differently (see `ROLLING_VALIDATION.md`).

One segment stands out from the rest: borrower groups of size 8 or more showed a false positive rate about
2x the overall rate, the one place this audit raised a [HIGH FPR] flag rather than an under-flag note. Every
other flag raised was an under-flag, listed in full below.

Bias flags raised by this audit, exactly as generated (state names relabeled):

```
  [UNDER-FLAG] State=State 3: flagging 0.3x its actual default rate
  [UNDER-FLAG] State=State 2: flagging 0.2x its actual default rate
  [UNDER-FLAG] State=State 8: flagging 0.4x its actual default rate
  [UNDER-FLAG] State=State 10 (duplicate casing of State 1 in source): flagging 0.4x its actual default rate
  [UNDER-FLAG] State=State 6: flagging 0.3x its actual default rate
  [UNDER-FLAG] State=State 7: flagging 0.4x its actual default rate
  [UNDER-FLAG] Loan Age Quartile=Q4 (old): flagging 0.4x its actual default rate
  [UNDER-FLAG] Loan Age Quartile=Q3: flagging 0.4x its actual default rate
  [UNDER-FLAG] Loan Age Quartile=Q2: flagging 0.4x its actual default rate
  [UNDER-FLAG] Loan Age Quartile=Q1 (new): flagging 0.4x its actual default rate
  [UNDER-FLAG] Balance Quartile=Q1 (small): flagging 0.4x its actual default rate
  [UNDER-FLAG] Balance Quartile=Q2: flagging 0.3x its actual default rate
  [UNDER-FLAG] Balance Quartile=Q3: flagging 0.4x its actual default rate
  [UNDER-FLAG] Balance Quartile=Q4 (large): flagging 0.3x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=25.0: flagging 0.4x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=24.0: flagging 0.4x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=4.0: flagging 0.0x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=5.0: flagging 0.0x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=10.0: flagging 0.0x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=2.0: flagging 0.0x its actual default rate
  [UNDER-FLAG] Loan Tenure (months)=8.0: flagging 0.0x its actual default rate
  [HIGH FPR]   Group Size=8+: FPR=0.012 (2.0x overall)
  [UNDER-FLAG] Group Size=6-7: flagging 0.4x its actual default rate
  [UNDER-FLAG] Group Size=4-5: flagging 0.3x its actual default rate
  [UNDER-FLAG] Branch Overdue Rate Quartile=Q4 (stressed): flagging 0.3x its actual default rate
  [UNDER-FLAG] Branch Overdue Rate Quartile=Q3: flagging 0.3x its actual default rate
  [UNDER-FLAG] Branch Overdue Rate Quartile=Q1 (clean): flagging 0.4x its actual default rate
```

Note on data quality visible in this audit: the state dimension has two pairs of duplicate buckets caused
by inconsistent capitalization in the source state field (State 1 appears twice, once under each casing,
and likewise for State 2). That's reported faithfully above rather than silently merged, since this is a
historical artifact being disclosed as it was generated, but it is itself a small, genuine data-quality
issue worth fixing in any future rerun.

## Demographic tier profile (v0.11.0, scored Aug 2026, checked against Sep 2026 actuals)

Full bucket-level numbers are in `FAIRNESS_DEMOGRAPHIC_TIER.csv`. This breaks the model's 5 risk tiers down
by age bucket and by an occupation-derived risk group (High, Medium, Low, or Unknown), checked against real
Sep 2026 outcomes.

The coverage caveat matters more than any individual number here: only 16,299 of 122,570 scored accounts,
about 13.3 percent, have any demographic data at all, and that 13.3 percent is skewed toward older and more
delinquent accounts, since the customer-details file this join relies on covers roughly 46 percent of all
demand accounts overall but only a small slice of the specific currently-current population this model
scores. So the age and occupation breakdowns below describe the identified minority of flagged accounts,
not the book as a whole, and should not be read as representative demographic coverage.

Within that caveat, default rate rises with the Critical and High tiers as expected and generally rises with
occupation risk group severity (High Risk occupation group shows a higher default rate than Low Risk in most
tiers), which is the expected, consistent direction rather than an inversion that would flag a problem. Age
buckets inside the Critical and High tiers show meaningfully elevated default rates fairly evenly across the
age range (no single age band stands out as dramatically over- or under-represented among genuine not-paid accounts
within this small, non-representative identified slice), though with only 13 percent demographic coverage,
this is not a basis for a confident age-fairness conclusion either way.
