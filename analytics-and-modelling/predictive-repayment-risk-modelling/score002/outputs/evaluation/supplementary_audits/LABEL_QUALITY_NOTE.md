# SCORE002: Label Quality, Blank Deposit Status Treated as Not Paid

`labels.py` defines the training label as 1 (did not pay) when the outcome month's `deposit_status` is
either an explicit non-paid status ("Short Paid") or blank/missing entirely. This note states plainly what
was actually checked about that choice, and what it does not settle.

`build_label_ew` now also returns `label_outcome_category` (`paid`, `explicit_short_paid`, `blank_missing`,
or `other_unexpected`) alongside the binary label, so this breakdown is a first-class, tested part of the
code, not a one-off investigation script. The numbers below are reproduced directly from running that code
against a real month (Jul to Aug 2026), and they match the two earlier ad-hoc investigations
(`label_basis.json` and `label_audit_summary.csv`) exactly.

## What was checked

Reproduced directly from `build_label_ew` on the Jul to Aug 2026 window: 128,489 accounts labelled, 4,478
positive (3.49 percent). Of those 4,478 positives:

- 4,277 (95.5 percent) are `blank_missing`, 201 (4.5 percent) are `explicit_short_paid`, 0 are
  `other_unexpected`. Blank status is the overwhelming majority of the positive label, not a small edge
  case, confirmed by the code itself, not just an earlier one-off script.
- Of the blank-status "not paid" accounts, only 28.9 and 24.9 percent (across the two windows originally
  checked) were actually past due (dpd greater than 0) at the very next snapshot.
- For comparison, genuinely paid accounts show a past-due rate at the next snapshot of only 0.6 and 0.7
  percent.

## How to read that

Blank status is not meaningless noise: a blank-status account is roughly 28 to 46 times more likely to show
up past due next time than a genuinely paid account is (28.9 percent versus 0.6 percent, and 24.9 percent
versus 0.7 percent). That is a real, substantial difference, and it is the reason blank status is treated as
a risk signal rather than discarded.

At the same time, most blank-status "not paid" accounts, roughly 71 to 75 percent of them, are not showing
up past due at the very next check either. That is consistent with at least part of the blank-status
population being something other than a clean non-payment event: a feed or reporting delay, a status not yet
recorded at the time of extraction, or some other benign gap, rather than every blank record meaning the
same thing a recorded "Short Paid" does.

## What this does and does not settle

This was investigated and quantified, it was not glossed over. What it does not settle is which specific
mechanism is behind each blank record: no independent ground truth source (tracing the account forward
several more months, or cross-checking the bank's own system of record) was checked to confirm what blank
status actually means account by account. Treat the label as a validated, meaningfully-better-than-random
signal, not a perfectly clean ground truth, and treat this as an open item for a future independent check
rather than a resolved question.

Tracing blank-status accounts 2 to 3 months further forward than the next snapshot would sharpen this, but
is blocked for now by data availability: this project's monthly files currently stop at Sep 2026, so that
deeper check is not attempted here rather than attempted with incomplete data.
