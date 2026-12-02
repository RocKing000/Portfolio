# SCORE002 -- Executive Summary
**Model Version**: v0.19.0 | **Evaluation Date**: 2026-11-13
**Test Period**: Jul 2026 -> Aug 2026 | **Total Portfolio**: 128,489 accounts

---

## Overall Performance

| Metric | Value |
|--------|-------|
| Population | 128,489 accounts |
| Not-paid accounts | 4,478 (3.49%) |
| ROC-AUC (scored subset) | **0.8721** (95% CI: 0.865-0.879) |
| PR-AUC / Avg Precision | **0.4987** (95% CI: 0.480-0.517) |
| KS Statistic | 0.6007 |
| Brier Score | 0.0584 |
| Log Loss | 0.2091 |
| ECE (calibration error) | 0.0086 |

---

## Risk Band Summary

| Band | Accounts | % Portfolio | Not-paid accounts | Precision | Recall | Lift |
|------|----------|-------------|------------|-----------|--------|------|
| High Risk | 6,610 | 5.1% | 2,372 | 35.9% | 53.0% | 10.3x |
| Medium Risk | 5,044 | 3.9% | 205 | 4.1% | 4.6% | 1.2x |
| Low Risk | 116,835 | 90.9% | 1,901 | 1.6% | -- | -- |

**High Risk captures 53.0% of all not-paid accounts** while covering only 5.1% of the portfolio.
**High + Medium Risk captures 57.5%** in 9.1% of portfolio.

---

## Prioritization Effectiveness (Precision@K)

| K | Precision@K | Recall@K | Lift@K | TPs |
|---|-------------|----------|--------|-----|
| 100 | 0.800 | 0.018 | 22.9x | 80 |
| 250 | 0.748 | 0.042 | 21.5x | 187 |
| 500 | 0.698 | 0.078 | 20.0x | 349 |
| 1,000 | 0.672 | 0.150 | 19.3x | 672 |
| 2,500 | 0.626 | 0.349 | 18.0x | 1565 |
| 5,000 | 0.440 | 0.491 | 12.6x | 2200 |
| 10,000 | 0.261 | 0.584 | 7.5x | 2614 |
| 15,000 | 0.191 | 0.641 | 5.5x | 2870 |
| 20,000 | 0.152 | 0.677 | 4.3x | 3031 |

---

## Pre-Screen Gate Impact

- **94,069** accounts (73.2%) bypassed the model entirely (auto Low Risk): excluded from scoring, not confirmed safe
- Gate FN rate: **27.8%** of all not-paid accounts are in that bypassed population, so "bypassed" must not be read as "verified safe"
- 34,420 accounts entered the ML scoring pipeline

---

## Does the Full Pipeline Improve Over the Base Model?

**Yes, meaningfully, but compare on the same denominator.**

- EW model alone, against all 4,478 portfolio not-paid accounts (not just the 3,232 not-paid accounts inside the scored subset): Precision=0.659, Recall=0.294
- Full pipeline (High Risk band, all 128K), against the same 4,478: Precision=0.359, Recall=0.530
- On that matched denominator, the archetype layers add **+0.236 recall** (0.530 minus 0.294), not +0.122: the smaller figure comes from comparing the EW model's recall against its own scored subset (3,232 not-paid accounts) to the full pipeline's recall against the whole portfolio (4,478 not-paid accounts), two different denominators.
- Isolation Forest is the largest single incremental contributor: 293 new true positives, +6.5 percentage points of recall against the 4,478 portfolio not-paid accounts.
- BOCPD adds 94 new true positives, +2.1 percentage points of recall, by catching accounts in payment regime change.

---

## Key Strengths

1. **Strong discrimination**: AUC = 0.8721 on a 3.49% base rate population
2. **Efficient prioritization**: Top 1,000 accounts contain 672 not-paid accounts (67.2% precision, 19.3x lift)
3. **Operational efficiency**: Gate removes 73% of the portfolio from ML scoring (not a safety guarantee; see gate FN rate below)
4. **Multi-layer architecture**: Each layer adds orthogonal signal
5. **Well-calibrated**: ECE = 0.0086 (low expected calibration error)

## Key Limitations

1. **Single test period**: Temporal stability cannot be fully assessed from one test month
2. **Gate FN rate**: 27.8% of not-paid accounts are misclassified as safe by the pre-screen gate
3. **Medium Risk precision**: Only 4.1% -- watch-list tier, not action targets
4. **High VIF features**: 34/57 features have VIF>=10 (expected for tree models)
5. **`state` feature**: Decorrelated with target (r=0.0016, p=0.58) -- adds no value
