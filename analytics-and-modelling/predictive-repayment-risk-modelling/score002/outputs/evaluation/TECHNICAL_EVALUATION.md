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
| Defaulters (missed Aug 2026 payment) | 4,478 (3.49%) |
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

## 5. Ablation Results

| Config | Precision | Recall | F1 | Flagged |
|--------|-----------|--------|-----|---------|
| EW_only | 0.6587 | 0.2939 | 0.4064 | 1,998 |
| EW+BOCPD | 0.5846 | 0.3149 | 0.4093 | 2,412 |
| EW+IF | 0.3977 | 0.3593 | 0.3775 | 4,046 |
| EW+BOCPD+IF | 0.3818 | 0.3803 | 0.3811 | 4,460 |
| No_IF | 0.5846 | 0.3149 | 0.4093 | 2,412 |
| No_BOCPD | 0.3977 | 0.3593 | 0.3775 | 4,046 |
| Full_Pipeline | 0.3589 | 0.5297 | 0.4278 | 6,610 |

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
- Feature importance: native HGBC `feature_importances_` (mean decrease in impurity across trees)
- No PII in any evaluation output -- all results are aggregate only
