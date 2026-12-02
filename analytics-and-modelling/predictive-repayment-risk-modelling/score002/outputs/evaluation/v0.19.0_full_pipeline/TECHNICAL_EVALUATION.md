# SCORE002 -- Technical Evaluation Report
**Model**: v0.19.0 | **Date**: 2026-11-13 | **Test**: 2026-07 to 2026-08

## 1. Architecture

- **Base model**: HistGradientBoostingClassifier, IsotonicCalibratedPipeline
- **Features**: 57 (payment behaviour, group/peer signals, POS, branch/RM, loan lifecycle, interactions)
- **Training**: 9 pairs (Oct 2025-Jun 2026 to Nov 2025-Jul 2026), temporal decay=0.70
- **Class weight**: 1:194 (positive:negative)
- **HPO**: Optuna TPE, 20 trials, F2 objective (beta=2), best val_f2=0.4595
- **8-layer pipeline**: EW -> BOCPD -> Contagion -> CrossDiverger -> PeerOutlier -> SilentFirst -> IF -> LogicGate
- **Pre-screen gate**: 15 conjunctive conditions, FN rate = 27.82%
- **Fast-exit**: ew_score < 0.015 AND group_delinquency_rate < 0.05

## 2. Dataset

| Item | Value |
|------|-------|
| Total accounts (B0 snapshot Jul 2026) | 128,489 |
| Not-paid accounts (next-month status) | 4,478 (3.49%) |
| Class imbalance ratio | 1:27 |
| Gate-safe (not scored) | 94,069 (73.2%) |
| Scored by pipeline | 34,420 (26.8%) |
| Accounts excluded (not in next month) | 6,598 |
| Temporal contamination | None (strict train/test separation) |

## 3. Base Model Metrics (scored subset, n=34,420)

| Metric | Value |
|--------|-------|
| ROC-AUC | **0.8721** (95% CI: 0.8651-0.8788) |
| PR-AUC | **0.4987** (95% CI: 0.4799-0.5168) |
| KS Statistic | 0.6007 |
| Brier Score | 0.0584 |
| Log Loss | 0.2091 |
| ECE | 0.0086 |

### High Threshold (0.6) Metrics (scored subset)

| Metric | Value |
|--------|-------|
| TP | 1316 |
| FP | 682 |
| FN | 1916 |
| TN | 30506 |
| Precision | 0.6587 |
| Recall | 0.4072 |
| F1 | 0.5033 |
| F2 | 0.4408 |
| MCC | 0.4806 |
| Cohen's Kappa | 0.4649 |
| Balanced Accuracy | 0.6927 |

## 4. Full Pipeline Metrics (all 128,489 accounts)

| Config | Precision | Recall | F1 | F2 | Flagged |
|--------|-----------|--------|----|-------|---------|
| Pipeline High Risk | 0.3589 | 0.5297 | 0.4278 | 0.4836 | 6,610 |
| Pipeline High+Medium | 0.2211 | 0.5755 | 0.3195 | 0.4358 | 11,654 |

Note: section 3's "scored subset" rows and the `EW_High_all128k` / `EW_MedHigh_all128k` rows in
MODEL_METRICS.csv already include the 11 cheap rule-based filters from `filters.py`, not the EW
gradient-boosted model in isolation. The EW model alone (threshold 0.6, no filters) has recall 0.2939
against all 4,478 portfolio not-paid accounts; the filter-augmented rows in MODEL_METRICS.csv reach 0.4433 on the
same denominator. Treat "all128k" as "EW model plus cheap filters," not as the base model by itself.

## 5. Ablation Results

True removal-based reruns: each row is the pipeline actually run with only that layer subset present, not
a union of flags taken from one single full run. An earlier version of this table used the flag-union
shortcut and disclosed that as a limitation; it has been replaced with the real reruns below, which produce
different numbers for every row that has more than one layer, since a true rerun changes which accounts
reach a later layer as its residual, something a flag union cannot capture. EW_only and Full_Pipeline are
unaffected by the distinction (nothing to union for the first, nothing removed for the second) and their
numbers are unchanged.

| Config | Precision | Recall | F1 | Flagged |
|--------|-----------|--------|-----|---------|
| EW_only | 0.6587 | 0.2939 | 0.4064 | 1,998 |
| EW+BOCPD | 0.4995 | 0.4174 | 0.4547 | 3,742 |
| EW+IF | 0.4733 | 0.4493 | 0.4610 | 4,251 |
| EW+BOCPD+IF | 0.3931 | 0.5141 | 0.4455 | 5,856 |
| No_IF | 0.4557 | 0.4643 | 0.4600 | 4,562 |
| No_BOCPD | 0.3736 | 0.5197 | 0.4347 | 6,229 |
| Full_Pipeline | 0.3589 | 0.5297 | 0.4278 | 6,610 |

Reading the corrected numbers: BOCPD and the Isolation Forest each contribute more real, independent recall
than the old flag-union approximation suggested. Comparing No_IF (recall 0.4643, IF genuinely absent) to
Full_Pipeline (recall 0.5297, IF present) gives IF's true incremental recall, about 6.5 percentage points,
not the smaller, union-based estimate implied before. Comparing No_BOCPD (recall 0.5197) to Full_Pipeline
the same way gives BOCPD's true incremental contribution, about 1.0 percentage point. Both are directionally
consistent with the original flag-union table's qualitative story (archetype layers add real recall at the
cost of precision), just not numerically identical to it.

## 6. Layer Contribution

| Layer | Flagged | Precision | Incr. Recall | New TPs | New FPs |
|-------|---------|-----------|--------------|---------|---------|
| EW_High | 1,998 | 0.659 | 0.294 | 1316 | 682 |
| BOCPD | 414 | 0.227 | 0.021 | 94 | 320 |
| Contagion | 3,144 | 0.049 | 0.034 | 153 | 2991 |
| CrossDiverger | 25 | 0.120 | 0.001 | 3 | 22 |
| PeerOutlier | 0 | 0.000 | 0.000 | 0 | 0 |
| SilentFirst | 0 | 0.000 | 0.000 | 0 | 0 |
| IsoForest | 2,048 | 0.143 | 0.065 | 293 | 1755 |

## 7. Precision@K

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

## 8. Temporal Stability Note

Only a single test period (Jul->Aug 2026) is available.
Month-wise stability analysis requires at least 3-6 test periods.
The model was trained on 9 consecutive monthly pairs through Jun->Jul 2026.

## 9. Methodology Notes

- All metrics computed on actual held-out test data (Jul->Aug 2026 pair, never used for training/HPO)
- Bootstrap CIs: 1,000 iterations, random_state=42
- VIF computed via OLS regression for each feature against all others
- Feature importance: `FEATURE_IMPORTANCE.csv`'s `importance_proxy` column is the absolute Pearson
  correlation between each feature and the target, not native HGBC `feature_importances_`. HistGradientBoostingClassifier does not expose that attribute, so correlation is used as a cheaper stand-in; it
  disagrees in ranking with permutation or SHAP-based importance under heavy multicollinearity, and should
  be read as a screening signal, not a measure of each feature's actual contribution inside the trained model.
- No PII in any evaluation output -- all results are aggregate only
- DECILE_ANALYSIS.csv's decile 0 bucket (94,153 accounts) is not identical to the 94,069 gate-bypassed
  accounts reported elsewhere in this document. It also includes 84 accounts that were scored by the model
  and happened to receive a calibrated probability of exactly 0. None of those 84 went on to default, so
  the not-paid count and gate false-negative rate reported elsewhere are unaffected by this difference.
