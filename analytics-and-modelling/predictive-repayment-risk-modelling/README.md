# Predictive Repayment Risk Modelling: Prevention and Recovery

One system covering a microfinance (JLG, joint liability group) lending portfolio's repayment risk across
two lifecycle stages, not two unrelated models that happen to share a repository:

- **Prevention (score002)**: an account that is currently fully current, no overdue history at all. Will it
  miss its very next payment.
- **Recovery (score001)**: an account that is already overdue. Will it sustain a recovery (current again for
  3 consecutive months).

These two eligibility filters, `dpd == 0` and `dpd > 0`, are exhaustive and mutually exclusive: every
account in the portfolio, at any monthly snapshot, is in exactly one of the two populations, never both,
never neither. That is a real, structural fact already built into both systems independently, confirmed
directly against both codebases, not a framing invented after the fact. `run_portfolio_scoring.py` makes
that fact literal: it scores a full monthly snapshot by routing each account to whichever stage its current
`dpd` calls for, and writes one combined, portfolio-wide table.

Each stage keeps its own independently trained model, its own feature engineering, and its own label. What
is unified is the system-level framing, the directory structure, and the orchestrator, not a claim that
there is secretly one shared training pipeline. All figures below are aggregate model evaluation
statistics. No account level or personally identifying data is included anywhere in this directory.

## The problem

- Standard collections tooling scores accounts that are already overdue. By the time an account shows up
  there, the early warning window has already closed. That is the entire reason the prevention stage exists
  as something separate from the recovery stage, not a duplicate of it.
- Prevention is the harder of the two problems: there is no overdue signal to key off yet, only behavioural
  drift, and only about 3.5 to 4.5 percent of the currently-current population actually goes on to miss a
  payment. A trivial "predict nobody will miss" rule already scores above 96 percent accuracy, so the real
  task is beating that baseline with genuine discriminative signal, not producing a high number on an
  easier version of the problem.
- Recovery starts from a very different population: accounts already overdue, where current dpd and arrears
  depth are directly usable as inputs, a signal prevention structurally cannot have (its population is
  current by definition). That difference in available signal, not a difference in base rate (recovery's
  own positive rate, 4.17 percent, is comparable to prevention's 3.49 percent), is why the two stages'
  headline metrics should not be read side by side as if one model were simply better. See `COMPARISON.md`
  for the full analysis, including why evaluating an already-overdue population against a different,
  single-month "will it pay at all" question (common elsewhere) inflates numbers for an unrelated reason:
  base-rate saturation, not this stage's own training problem.

## Technical approach

**Prevention (score002)**
- Model: HistGradientBoostingClassifier, monotonic constraints on features with a known risk direction.
- Calibration: isotonic regression against the real observed outcome rate.
- Training: rolling 6 month window, evaluated on the very next month, which the model never saw. Band
  precision is reported out-of-sample (model and calibrator frozen before the test month) in
  `ROLLING_VALIDATION.md`; two such cycles are possible with the data available.
- The target is a next-month "not paid" status (mostly blank status records, see `LABEL_QUALITY_NOTE.md`),
  so results are about next-month payment-status risk, not confirmed missed instalments.
- Features: 27 engineered inputs (payment behaviour, borrower group dynamics, branch and relationship
  manager portfolio quality, a secondary portfolio tracking feed), reduced from an original 57 through a no
  retrain ablation study.
- Risk bands: calibrated probability threshold, not a fixed list size (High >= 80%, Medium 50-80%, Low
  below 50%), so list size tracks how much real risk exists that month.
- Multi layer detection beyond the base model: Bayesian online change point detection, Isolation Forest,
  group/peer contagion detectors, a rule based logic gate that promotes an account only when multiple
  independent signals agree.
- Validation: 3 independently retrained models, each scored one month forward it never saw in training.
- Explainability: per account reason codes from the trained model's own SHAP contributions.

**Recovery (score001)**
- Model: HistGradientBoostingClassifier, calibrated with a version-stable isotonic/sigmoid wrapper (the
  removed `CalibratedClassifierCV(cv="prefit")` API, fixed here rather than left broken).
- Features: 22 inputs, dominated by current dpd, loan/balance structure, and group/branch/RM aggregates,
  since the population is already overdue and its own trajectory is the strongest signal.
- Label: `dpd == 0` at 3 consecutive future snapshots (a sustained recovery, not a one-off catch-up
  payment).
- Risk bands: rank based (top 2,000 High, next 3,000 Medium in `run_portfolio_scoring.py`), not a fixed
  probability threshold, since this model's scores cluster tightly near zero for most of its population and
  a fixed cut would put nearly everyone in one band. Ranking still separates real risk, per its own
  validated Precision@K table.
- Policy layer: `constraints.py` separates the prediction from whether an account is actually eligible for
  a given collection action (legal, regulatory, or operational holds), so a high risk score cannot bypass a
  hard constraint.

## Verified results

- ROC AUC: 0.8721 (95% CI 0.865 to 0.879), PR AUC 0.4987 on a 3.49 percent base rate, measured on the
  34,420 of 128,489 accounts that actually reach the prevention model after the pre-screen gate.
- Precision at 1,000: 0.672. Against the whole portfolio's 3.49 percent base rate that is a 19.3x lift;
  against the scored population's own 9.39 percent base rate it is about 7.2x. Both are real, they answer
  different questions.
- High Risk band (full pipeline, v0.19.0 generation): 5.1 percent of the book, captures 53.0 percent of all
  not-paid accounts, 35.9 percent hit rate, a 10.3x lift.
- Pre screen gate: removes 73 percent of the portfolio from ML scoring, not a claim that those accounts are
  safe. 27.8 percent of all real not-paid accounts are inside that removed population, the gate's measured false
  negative rate, monitored for exactly that reason.
- Recovery model (retrained and reverified in this repository): test ROC-AUC 0.9487, F1 0.6842, Precision
  0.7339, Recall 0.6408, on its own 13,608-account held-out test set, a 4.17 percent positive rate (recovers),
  comparable to prevention's own 3.49 percent. The AUC gap between the two stages is not a base-rate
  artifact, both are rare-positive-class problems at a similar rate; see `COMPARISON.md` for the real reason
  (signal availability, not population skew). That held-out test set is a same-month account-hash split, not
  a later month; `RECOVERY_FORWARD_VALIDATION.md` adds a genuine forward-month check on top of it.

Two model generations exist for the prevention stage, and `score002/outputs/evaluation/` is physically
split by generation so this isn't just a prose claim:
- `v0.19.0_full_pipeline/`: 57 features, the full multi layer pipeline, tested on Jul to Aug 2026. The
  "Verified results" above belong to this folder, including a true removal-based ablation (not a flag
  union) and several caveats the evaluation documents about its own numbers rather than hiding.
- `v0.20.0_live_model/`: the reduced 27 feature live model, validated across 2 out-of-sample cycles
  (calibrated on a later month than training, tested on the month after; the original in-sample 3 cycle
  tables are kept and labelled as such) in `ROLLING_VALIDATION.md`/`.csv`/`_OOS.csv`, including a section explaining that training and calibration are
  two separate steps (the raw model is rank-tiered; a separate isotonic calibrator, fit against real
  held-out outcomes, produces the live probability bands).
- `supplementary_audits/`: a subgroup fairness audit run against **both** the live v0.20.0 model and the
  older generation it supersedes (a real before/after, not just the old result relabelled historical), a
  label quality note quantifying how the prevention stage's training label handles a blank payment status,
  `MONITORING.md` documenting the PSI/calibration-drift/retrain-decision module, and
  `RECOVERY_FORWARD_VALIDATION.md`, a genuine forward-month check for the recovery stage.
- `model_registry/`: the real trained artifacts behind every number above (raw models and isotonic
  calibrators for v0.19.0, v0.20.0, and its 2 rolling cycles), not just a description of them.

## Optimizing the metric is not the same as solving the problem

A model can be pushed toward 90 percent plus precision, recall, F1, or accuracy without doing anything
useful, if the number is reached the wrong way. Three failure modes shaped how the prevention stage is
evaluated and deployed:

- Population selection: scoring only accounts that are already seriously overdue inherits a 90 percent
  plus base rate, since a long overdue account is very likely to still be overdue next month. High
  precision and recall there mostly restate how sticky delinquency already is. It is not evidence of skill
  at the harder task prevention targets: separating a non obvious few percent from an otherwise identical
  looking majority. This is also exactly why the recovery stage's own 0.9487 AUC above should not be read
  side by side with prevention's 0.8721 as if one model were simply better: recovery can see an account's
  current dpd and arrears depth, a strong, directly available signal; prevention structurally cannot, since
  its population is current by definition and that signal does not exist yet. The two numbers are not
  measuring comparable difficulty, they reflect different signal availability. See `COMPARISON.md`.
- Trivial rules satisfy metrics without adding value: a rule that flags every account in an already overdue
  list gets 100 percent recall and precision equal to the base rate by construction, with zero accounts
  predicted safe. It adds no triage value, since it does not shrink a large population into a list that
  limited field or call capacity can actually act on.
- Threshold and recall tradeoffs: raising the classification threshold to chase a higher precision number
  mechanically shrinks the flagged list and lowers recall, meaning fewer real early risks are caught. For
  an early warning system, catching deterioration before it becomes obvious is the entire point, so tuning
  purely for precision works against the objective the model exists to serve.

Conclusion: a metric is only meaningful relative to the population and the decision it supports. This
project validates each stage on its own realistic population, with the base rate that population actually
has, and sets thresholds by what they do to real coverage and capacity, not by how close the headline
number can be pushed to a round figure.

## Running the system

`run_portfolio_scoring.py` scores a full monthly snapshot end to end:

```
py run_portfolio_scoring.py --obs-month 2026-08 --outcome-month 2026-09
```

It builds the feature panel once per stage from each package's own public entry points, scores the
`dpd == 0` slice with score002 and the `dpd > 0` slice with score001, asserts the two slices never overlap,
and writes one combined CSV with a `stage` column. Verified end to end against a real monthly snapshot:
218,299 accounts routed with zero overlap.

## Repository layout

```
score001/                 recovery stage
  requirements.txt
  config.py               feature registry, column maps, file paths, label/monitoring config
  model.py                training, version-stable isotonic/sigmoid calibration, scoring
  features.py             raw demand file -> engineered feature matrix
  customer_features.py    age / occupation-risk join
  labels.py                label construction (sustained recovery and related labels)
  constraints.py          eligibility and policy layer, independent of the risk score
  monitoring.py           PSI, KS drift, score distribution, precision monitoring (the pattern
                         score002/monitoring.py was adapted from)
  validation.py           input data-quality gate (SafeMode)
  evaluation.py           confusion matrix, cost sensitivity, McNemar, precision@K
  pipeline.py             scoring pipeline
  run_training.py         training entry point
  run_scoring.py          live scoring + head-to-head evaluation entry point
  tests/                  fully synthetic test suite (56 tests), no sanitization needed
  model_registry/0.1.0/   the trained, retrained-for-this-repo artifact

score002/                 prevention stage
  requirements.txt
  config.py               feature list, training windows, risk band thresholds
  model.py                training, isotonic calibration, threshold and rank tiering
  panel.py                training panel construction (T to T+1 labelled pairs; depends on
                         score001.features for the shared raw feature-engineering step)
  labels.py               label definition, including the 3-way paid/short-paid/blank breakdown
  filters.py              pre screen gate and rule based band overrides
  reasons.py              SHAP based per account reason codes
  pipeline.py             multi layer scoring orchestration
  ew_layer.py             the base model as a pipeline layer
  bocpd_layer.py          Bayesian online change point detection (regime shifts)
  if_layer.py             Isolation Forest (structural anomalies)
  contagion_layer.py      group and peer contagion detectors
  archetype_layers.py     cross system divergence and silent first timer detectors
  logic_gate.py           compound signal band promotion and reason/action codes
  pos_features.py         secondary portfolio tracking feature loader
  monitoring.py           PSI, KS drift, calibration-gap tracking, retrain/rollback decision logic
  run_training.py         v0.19.0 training entry point
  run_training_v020.py    v0.20.0 training entry point (reduced feature set, rolling window)
  run_scoring.py          live scoring entry point
  data_store/             parquet caching layer for the engineered feature panel
  tests/                  synthetic-data unit tests (run `py tests/test_core.py` from inside
                         score002/, or use pytest)
  outputs/evaluation/
    v0.19.0_full_pipeline/   the full write up: confusion matrices, calibration, precision/recall
                             at K, true removal-based ablation, decile analysis, charts
    v0.20.0_live_model/      ROLLING_VALIDATION.md/.csv/_OOS.csv (out-of-sample bands plus in-sample reference, how
                             training and calibration are two separate steps)
    supplementary_audits/   FAIRNESS_AUDIT.md (both model generations), LABEL_QUALITY_NOTE.md,
                             MONITORING.md, RECOVERY_FORWARD_VALIDATION.md
  model_registry/            the real artifacts behind every number above: raw models for
                             0.19.0, 0.20.0, and its 2 rolling cycles, plus the isotonic
                             calibrators the live model actually scores through

run_portfolio_scoring.py   the orchestrator described above
COMPARISON.md              why the two stages' metrics are not comparable to each other
```
