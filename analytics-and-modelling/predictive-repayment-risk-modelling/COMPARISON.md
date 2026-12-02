# Why the two stages' numbers are not directly comparable

Both score001 (recovery) and score002 (prevention) report strong-looking aggregate numbers. Reading them
side by side as if one model were simply better than the other would be a mistake, for a specific, checkable
reason, not a vague disclaimer.

## The two populations, confirmed directly against both codebases

- score002 only ever scores accounts filtered to `dpd == 0` (`score002/panel.py`, `build_pair(...,
  current_only=True)`).
- score001 only ever scores accounts filtered to `dpd > 0` (`score001/run_scoring.py`, `aug_eng[dpd > 0]`).

These two filters are exhaustive and mutually exclusive: every account in the portfolio, at any monthly
snapshot, is in exactly one of the two populations, never both, never neither.

## Their own internal base rates are actually comparable, this is not a base-rate trick

It would be easy to assume recovery's higher AUC (0.9487 vs prevention's 0.8721, both verified in this
repository) comes from an easier, more lopsided base rate. Checked directly against both models' own test
metadata, that is not what is happening:

- Prevention's test set: 3.49 percent positive rate (will miss next payment).
- Recovery's test set: 4.17 percent positive rate (will sustain recovery).

Both are rare-positive-class problems at a similar rate. A trivial "predict the majority class" baseline
would score about 96 to 97 percent accuracy on either one. Neither model is quietly solving an easier,
more saturated version of its problem than the other.

## The real reason: signal availability, not population skew

Recovery can use an account's current dpd and arrears depth directly as model inputs, exactly the kind of
signal that tells you an account is already in trouble. Prevention structurally cannot: its population is
current (`dpd == 0`) by definition, so that signal does not exist yet for the accounts it scores. Recovery's
higher AUC reflects having a strong, directly observable predictor available. Prevention's lower AUC
reflects operating one step earlier in the account lifecycle, before any such signal exists, which is also
exactly why prevention exists as a separate stage at all: by the time an account shows observable distress,
it has already left prevention's population and become recovery's problem. A harder number, on a genuinely
harder and earlier task, is not a worse model.

## A different, unrelated trap worth naming explicitly

A separate, well-known trap sometimes conflated with this one: if a model is evaluated on an already-overdue
population against a different ground truth, "will this account pay at all next month" rather than "will it
sustain a 3-month recovery," the positive rate on that different question can be 90 percent or higher, since
an account that has been overdue for months is very likely to still be overdue next month regardless of
what any model predicts. A model scored that way can look spectacular on raw accuracy or recall while adding
little real discriminative skill, since flagging almost everyone in that population is already close to
correct by construction. That is not what score001's own reported numbers above measure (its 4.17 percent
test positive rate is its own training label, sustained recovery, not that different single-month question),
but it is a trap worth watching for in general whenever a recovery-style model's numbers are compared across
different evaluation setups, not just within this project.

## What this means in practice

- Use prevention's numbers to judge how well very early, pre-distress risk is being caught.
- Use recovery's numbers to judge how well already-distressed accounts' collection effort is being
  prioritized.
- Do not use one stage's AUC, precision, or recall as a benchmark for whether the other stage is "good
  enough." They answer different operational questions, on different populations, with different signal
  available, at different points in an account's life.
