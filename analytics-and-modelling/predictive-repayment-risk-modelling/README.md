# Predicting repayment risk

Two models that help a lending team decide whom to contact first.

| Model | Accounts it looks at | What it predicts |
|---|---|---|
| Early warning | Paying today | Who will miss the next payment |
| Recovery | Already overdue | Who will become fully up to date and stay that way |

An account is handled by one model or the other, never both.

## Results

* Early warning: 62% of listed accounts went on to miss a payment, against 3.3% of all accounts.
* Recovery: 5% of listed accounts recovered, against 0.4% of all overdue accounts.

Full results are in [EVALUATION.md](EVALUATION.md) and [results_by_branch](results_by_branch/).

## What is here

| Folder or file | Contents |
|---|---|
| `score002/` | Early warning model: code, tests and the trained model |
| `score001/` | Recovery model: code, tests and the trained model |
| `run_portfolio_scoring.py` | Scores every account with the right model |
| `results_by_branch/` | Results for each branch |

## Data

No account data is included. Branch and region names inside the trained models are replaced by codes, so to score
new data the models need to be retrained on it.

## Running the tests

Install the packages in `requirements-lock.txt`, then run `pytest score001/tests score002/tests`.
The tests use made-up data.
