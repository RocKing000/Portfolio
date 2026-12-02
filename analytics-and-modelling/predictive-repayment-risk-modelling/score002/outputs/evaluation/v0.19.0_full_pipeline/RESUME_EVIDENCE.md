# SCORE002 -- Resume Evidence
**Evaluation Date**: 2026-11-13 | **Model**: v0.19.0 | **Test**: Jul->Aug 2026

All claims below are verified against actual evaluation on 128,489 accounts.
No PII. Claims reference aggregate model performance only.

---

## Verified Claims

| Claim | Supporting Metric | Artifact | Confidence |
|-------|------------------|----------|------------|
| Engineered 57 behavioral + social features for JLG lending risk | 57 features in EW_MODEL_FEATURES | FEATURE_IMPORTANCE.csv | **Verified** |
| Built 8-layer ML pipeline (base model + 7 archetype detectors) | Pipeline architecture, run_pipeline.py | TECHNICAL_EVALUATION.md | **Verified** |
| Evaluated on 128,489-account microfinance portfolio | build_pair output, test set size | evaluation_metadata.json | **Verified** |
| ROC-AUC = 0.8721 (95% CI: 0.865-0.879) | roc_auc_score on 34,420 scored accounts | MODEL_METRICS.csv | **Verified** |
| PR-AUC = 0.4987 on 3.49% base rate | average_precision_score | MODEL_METRICS.csv | **Verified** |
| Precision@1,000 = 0.672 (19.3x lift, 672 not-paid accounts in top 1K) | Precision@K evaluation | PRECISION_RECALL_AT_K.csv | **Verified** |
| Precision@5,000 = 0.440 (12.6x lift) | Precision@K evaluation | PRECISION_RECALL_AT_K.csv | **Verified** |
| High Risk band: 6,610 accounts (5.1%) captures 53.0% of not-paid accounts | Band analysis | RISK_BAND_ANALYSIS.csv | **Verified** |
| 35.9% default rate in High Risk (10.3x lift over 0.035 base) | Band precision / base rate | RISK_BAND_ANALYSIS.csv | **Verified** |
| Pre-screen gate removes 73% of portfolio from ML scoring (gate FN rate 27.8%, not a safety guarantee) | Gate analysis | evaluation_metadata.json | **Verified** |
| Multi-layer architecture improves recall by +0.236 vs EW model alone, same 4,478 not-paid-account denominator (0.530 vs 0.294) | Ablation: EW_only vs Full_Pipeline | ABLATION_RESULTS.csv | **Verified** |
| Isolation Forest contributes 6.5% incremental recall | Layer contribution analysis | LAYER_CONTRIBUTION.csv | **Verified** |
| BOCPD contributes 2.1% incremental recall | Layer contribution analysis | LAYER_CONTRIBUTION.csv | **Verified** |
| KS Statistic = 0.6007 | ROC curve max separation | MODEL_METRICS.csv | **Verified** |
| Trained on 9-month temporal window with exponential decay (gamma=0.70) | config.py, run_training.py | evaluation_metadata.json | **Verified** |
| HPO via Optuna TPE (20 trials, F2-optimized, beta=2) | best_params_v0.18.0.json | evaluation_metadata.json | **Verified** |

## Conditional Claims

| Claim | Condition | Confidence |
|-------|-----------|------------|
| Temporal stability demonstrated | Requires multi-month test periods -- only 1 available | **Conditional** |
| Cross-segment fairness verified | Requires segment-level breakdown -- not computed here | **Conditional** |
| Calibration is production-grade | ECE=0.0086 is good; more calibration data would strengthen this | **Conditional** |

## Unsupported Claims

- **Production deployment**: Model is R&D/evaluation stage only
- **Causal inference**: Feature importance does not imply causality
- **Financial ROI**: No intervention outcome data available

---

## Sample Resume Bullet Points

> Built an 8-layer ML risk-scoring pipeline for a 128,489-account microfinance portfolio, achieving
> ROC-AUC = 0.8721 and 36% precision in the High Risk band (10x lift over baseline).

> Engineered 57 behavioral, temporal, and group-social features; designed a pre-screen gate that removes
> 73% of accounts from ML scoring, reducing unnecessary field interventions, with a monitored 27.8% gate
> false-negative rate.

> Stacked Bayesian change-point detection (BOCPD), Isolation Forest, and contagion-spread detection
> to add 23.6pp recall over the base gradient-boosted model on the same not-paid-account denominator,
> with Precision@1,000 = 0.672 (19.3x lift over the full-portfolio base rate).
