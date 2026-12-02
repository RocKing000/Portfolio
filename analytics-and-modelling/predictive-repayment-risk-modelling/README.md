# SCORE002: Early Warning Risk Model

A machine learning system that flags microfinance (JLG, joint liability group) loan accounts likely to
miss their very next payment, while they are still fully current with no overdue history at all.

All figures below are aggregate model evaluation statistics. No account level or personally identifying
data is included anywhere in this directory.

## The problem

- Standard collections tooling scores accounts that are already overdue. By the time an account shows up
  there, the early warning window has already closed.
- SCORE002 scores accounts that are currently fully current (0 days past due) and predicts whether they
  will miss their next payment.
- This is harder than scoring an already overdue account: there is no overdue signal to key off yet, only
  behavioural drift.
- Only about 3.5 to 4.5 percent of this population actually goes on to miss a payment.
- A trivial "predict nobody will miss" rule already scores above 96 percent accuracy. The real task is
  beating that baseline with genuine discriminative signal, not producing a high number on an easier
  version of the problem.

## Technical approach

- Model: HistGradientBoostingClassifier (scikit-learn), with monotonic constraints on features that have
  a known risk direction (for example, a rising payment ratio can only lower risk, never raise it).
- Calibration: isotonic regression against the real observed outcome rate.
- Training: rolling 6 month window, evaluated on the very next month, which the model never saw during
  training.
- Features: 27 engineered inputs covering payment behaviour (ratios, streaks, trend, sudden regime
  changes), borrower group dynamics (delinquency rate, peer deviation, contagion deltas), branch and
  relationship manager portfolio quality, and a secondary portfolio tracking feed as a cross system check.
- Feature selection: reduced from an original 57 through a no retrain ablation study. Features were
  dropped only where holding them constant left AUC, average precision, and precision at K unchanged
  across six rolling folds.
- Risk bands: set by calibrated probability threshold, not a fixed list size. High is 80 percent or
  higher calibrated probability of missing, Medium is 50 to 80 percent, Low is below 50 percent. This
  keeps list size tied to how much real risk exists that month, not an assumed capacity.
- Multi layer detection beyond the base model:
  - Bayesian online change point detection for sudden regime shifts
  - Isolation Forest for structurally anomalous accounts
  - group and peer contagion detectors
  - a rule based logic gate that promotes an account only when multiple independent signals agree
- Validation: three independently retrained models, each trained on its own 6 month window and scored one
  month forward it never saw in training, confirming the risk bands are stable and not a one month
  artifact.
- Explainability: per account reason codes generated from the trained model's own SHAP contributions, not
  hand set thresholds.

Two model generations exist in this project, and `score002/outputs/evaluation/` is physically split by
generation so this isn't just a prose claim:
- `v0.19.0_full_pipeline/`: 57 features, isotonic calibrated, the full multi layer pipeline described
  above, tested on the Jul to Aug 2026 pair. The "Verified results" below belong to this folder.
- `v0.20.0_live_model/`: the reduced 27 feature version with calibrated threshold bands, validated across
  3 independently retrained cycles (`ROLLING_VALIDATION.md`/`.csv`). This is the live model.
- `supplementary_audits/`: a subgroup fairness audit against an older model generation still (v0.8.5/
  v0.11.0, explicitly flagged as historical, not v0.20.0), and a label quality note quantifying how the
  training label handles a blank payment status.

Do not read the "Verified results" numbers below as describing v0.20.0 directly, they are the older
generation's own evaluation bundle.

## Verified results

- ROC AUC: 0.8721 (95% CI 0.865 to 0.879), PR AUC 0.4987 on a 3.49 percent base rate. Both are measured on
  the 34,420 of 128,489 accounts that actually reach the model. The other 73 percent are screened out by
  the pre screen gate before scoring (see below), so these two numbers describe discrimination within the
  scored population, not the whole portfolio.
- Precision at 1,000: 0.672. Against the whole portfolio's 3.49 percent base rate that is a 19.3x lift.
  Against the scored population's own 9.39 percent base rate (since the top 1,000 are chosen only from the
  34,420 already past the gate) the lift is about 7.2x. Both are real, they just answer different
  questions, and the ranking inside a large group of tied scores can move a handful of accounts in or out
  of the top 1,000.
- High Risk band (full pipeline, v0.19.0 generation): 5.1 percent of the book, captures 53.0 percent of
  all defaulters, 35.9 percent hit rate, a 10.3x lift. A small, actionable list still recovers over half of
  all real risk in the portfolio.
- Pre screen gate: removes 73 percent of the portfolio from ML scoring, not a claim that those accounts are
  safe. 27.8 percent of all real defaulters are inside that removed population, which is the gate's
  measured false negative rate and is monitored for exactly that reason.

Full evaluation artifacts, including confusion matrices, the calibration curve, precision and recall at K
tables, an ablation study of what each architectural layer adds, and decile analysis, are in
`score002/outputs/evaluation/v0.19.0_full_pipeline/`. That folder documents several known caveats in its own
numbers (denominator mismatches, a mislabelled bucket, an ablation methodology note) directly in
`TECHNICAL_EVALUATION.md` and `EXECUTIVE_SUMMARY.md`, rather than hiding them. The 3 cycle rolling
validation for the live model is in `score002/outputs/evaluation/v0.20.0_live_model/`. A subgroup fairness
audit and a label quality note are in `score002/outputs/evaluation/supplementary_audits/`, both stating
plainly what they do and do not establish.

## Optimizing the metric is not the same as solving the problem

A model can be pushed toward 90 percent plus precision, recall, F1, or accuracy without doing anything
useful, if the number is reached the wrong way. Three failure modes shaped how this model is evaluated
and deployed:

- Population selection: scoring only accounts that are already seriously overdue inherits a 90 to 95
  percent base rate, since a long overdue account is very likely to still be overdue next month. High
  precision and recall there mostly restate how sticky delinquency already is. It is not evidence of
  skill at the harder task this model targets: separating a non obvious few percent from an otherwise
  identical looking majority.
- Trivial rules satisfy metrics without adding value: a rule that flags every account in an already
  overdue list gets 100 percent recall and precision equal to the base rate by construction, with zero
  accounts predicted safe. It adds no triage value, since it does not shrink a large population into a
  list that limited field or call capacity can actually act on.
- Threshold and recall tradeoffs: raising the classification threshold to chase a higher precision number
  mechanically shrinks the flagged list and lowers recall, meaning fewer real early risks are caught. For
  an early warning system, catching deterioration before it becomes obvious is the entire point, so tuning
  purely for precision works against the objective the model exists to serve.

Conclusion: a metric is only meaningful relative to the population and the decision it supports. This
project validates the model on the realistic, currently healthy population, with the base rate that
population actually has, and sets thresholds by what they do to real coverage and capacity, not by how
close the headline number can be pushed to a round figure.

## Repository layout

```
score002/
  requirements.txt       third-party packages the published code actually imports
  config.py              feature list, training windows, risk band thresholds
  model.py               training, isotonic calibration, threshold and rank tiering
  panel.py               training panel construction (T to T+1 labelled pairs)
  labels.py              label definition (did the account miss its next payment)
  filters.py             pre screen gate and rule based band overrides
  reasons.py             SHAP based per account reason codes
  pipeline.py            multi layer scoring orchestration
  ew_layer.py            the base model as a pipeline layer
  bocpd_layer.py         Bayesian online change point detection (regime shifts)
  if_layer.py            Isolation Forest (structural anomalies)
  contagion_layer.py     group and peer contagion detectors
  archetype_layers.py    cross system divergence and silent first timer detectors
  logic_gate.py          compound signal band promotion and reason/action codes
  pos_features.py        secondary portfolio tracking feature loader
  run_training.py        v0.19.0 training entry point
  run_training_v020.py   v0.20.0 training entry point (reduced feature set, rolling window)
  run_scoring.py         live scoring entry point
  data_store/            parquet caching layer for the engineered feature panel
  tests/                 synthetic-data unit tests for the modules that need no real data (run
                         `py tests/test_core.py` from inside score002/, or use pytest)
  outputs/evaluation/
    v0.19.0_full_pipeline/   the full write up: confusion matrices, calibration, precision/recall at K,
                             ablation, decile analysis, charts
    v0.20.0_live_model/      ROLLING_VALIDATION.md/.csv, the 3 cycle validation of the live model
    supplementary_audits/   FAIRNESS_AUDIT.md (historical, older model versions) and
                             LABEL_QUALITY_NOTE.md
```
