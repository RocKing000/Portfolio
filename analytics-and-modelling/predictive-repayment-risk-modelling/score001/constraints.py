"""
P0: Eligibility and policy layer.

Separates the prediction engine from the intervention policy.
An account may have a high risk score but still be BLOCKED from collection action
due to legal, regulatory, or operational constraints.

IMPORTANT: The categories below are CANDIDATE control categories, not legal determinations.
Obtain approved requirements from the lender's compliance and legal teams before production use.
Each PolicyRule is configurable and version-controlled.

A blocked account CANNOT become eligible merely because the model predicts high risk.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime
from enum import Enum
from typing import Callable, Optional

import pandas as pd
import numpy as np


# ---------------------------------------------------------------------------
# Eligible action types
# ---------------------------------------------------------------------------
class ActionType(str, Enum):
    FIELD_COLLECTION  = "field_collection"
    PHONE_OUTREACH    = "phone_outreach"
    AUTOMATED_REMINDER = "automated_reminder"
    MANUAL_REVIEW     = "manual_review"
    TEMPORARILY_BLOCKED = "temporarily_blocked"
    EXCLUDED_COMPLIANCE = "excluded_compliance"


class ActionReversibility(str, Enum):
    REVERSIBLE    = "reversible"      # can undo (e.g., rescheduled visit)
    COMPENSATABLE = "compensatable"   # cannot undo but can offset (e.g., incorrect demand notice)
    IRREVERSIBLE  = "irreversible"    # cannot undo (e.g., field visit + NPA notice)


# ---------------------------------------------------------------------------
# Policy rule
# ---------------------------------------------------------------------------
@dataclass
class PolicyRule:
    rule_id: str
    version: str
    description: str
    # Condition: takes a row (dict or Series), returns True if rule APPLIES (account should be blocked/routed)
    condition: Callable[[dict], bool]
    # What action to assign when the condition is met
    action: ActionType
    # Reversibility of the action when triggered
    reversibility: ActionReversibility
    # Human-readable reason code for the action
    reason_code: str
    # Effective date of this rule
    effective_from: str = "2000-01-01"
    # Owner who approved this rule
    owner: str = "UNASSIGNED"
    # Whether this is a hard constraint (cannot be overridden by risk score)
    hard_constraint: bool = True

    def applies(self, row: dict) -> bool:
        try:
            return bool(self.condition(row))
        except Exception:
            return False


# ---------------------------------------------------------------------------
# Default rule set (candidate rules — MUST be reviewed by compliance)
# ---------------------------------------------------------------------------

def _is_npa(row: dict) -> bool:
    return str(row.get("npa_flag", "")).strip().upper() == "Y"


def _is_very_old_loan(row: dict) -> bool:
    # Loans older than 10 years are unusual; flag for review
    age = row.get("loan_age_days", None)
    return age is not None and not pd.isna(age) and age > 3650


def _is_zero_balance(row: dict) -> bool:
    bal = row.get("balance", None)
    return bal is not None and not pd.isna(bal) and float(bal) <= 0


def _is_dpd_extreme(row: dict) -> bool:
    # DPD > 720 days (2 years) — should be in SARFAESI or write-off territory
    dpd = row.get("dpd", None)
    return dpd is not None and not pd.isna(dpd) and float(dpd) > 720


def _dpd_is_null(row: dict) -> bool:
    dpd = row.get("dpd", None)
    return dpd is None or pd.isna(dpd)


DEFAULT_RULES: list[PolicyRule] = [
    PolicyRule(
        rule_id="C001",
        version="1.0",
        description="NPA accounts must follow SARFAESI procedures, not standard collections.",
        condition=_is_npa,
        action=ActionType.EXCLUDED_COMPLIANCE,
        reversibility=ActionReversibility.IRREVERSIBLE,
        reason_code="NPA_SARFAESI_REQUIRED",
        owner="COMPLIANCE_TEAM",
        hard_constraint=True,
    ),
    PolicyRule(
        rule_id="C002",
        version="1.0",
        description="Accounts with zero/negative balance may be closed. Route to manual review.",
        condition=_is_zero_balance,
        action=ActionType.MANUAL_REVIEW,
        reversibility=ActionReversibility.REVERSIBLE,
        reason_code="ZERO_BALANCE_ANOMALY",
        owner="OPS_TEAM",
        hard_constraint=False,
    ),
    PolicyRule(
        rule_id="C003",
        version="1.0",
        # PENDING COMPLIANCE REVIEW: 720-day threshold may be too low for this portfolio.
        # This portfolio's demand notices continue even beyond 720 DPD.
        # Exclude this rule from live scoring until compliance confirms the cutoff.
        description="DPD > 720 days — pending compliance confirmation of threshold.",
        condition=_is_dpd_extreme,
        action=ActionType.EXCLUDED_COMPLIANCE,
        reversibility=ActionReversibility.IRREVERSIBLE,
        reason_code="EXTREME_DPD_LEGAL_REVIEW",
        owner="COMPLIANCE_TEAM",
        hard_constraint=True,
    ),
    PolicyRule(
        rule_id="C004",
        version="1.0",
        description="Unknown DPD value — cannot determine collection eligibility.",
        condition=_dpd_is_null,
        action=ActionType.MANUAL_REVIEW,
        reversibility=ActionReversibility.REVERSIBLE,
        reason_code="UNKNOWN_DPD",
        owner="DATA_TEAM",
        hard_constraint=True,
    ),
    PolicyRule(
        rule_id="C005",
        version="1.0",
        description="Loan age > 10 years — unusual loan tenure, flag for review.",
        condition=_is_very_old_loan,
        action=ActionType.MANUAL_REVIEW,
        reversibility=ActionReversibility.REVERSIBLE,
        reason_code="UNUSUAL_LOAN_AGE",
        owner="OPS_TEAM",
        hard_constraint=False,
    ),
]

# Placeholder rules that must be filled in by compliance/legal team
# These are documented as unresolved decisions (see OUTSTANDING_DECISIONS.md)
PENDING_COMPLIANCE_RULES = [
    "CP001: Accounts under active RBI Fair Practices Code moratorium",
    "CP002: Accounts in group dissolution proceedings",
    "CP003: Accounts with active dispute in DRT/Lok Adalat",
    "CP004: Accounts with active insurance/death claims",
    "CP005: Accounts with court-ordered collection freeze",
    "CP006: Accounts with existing contact restriction (DNC list)",
    "CP007: Accounts already contacted this billing cycle (duplicate prevention)",
]


# ---------------------------------------------------------------------------
# Policy engine
# ---------------------------------------------------------------------------
@dataclass
class PolicyResult:
    account_no: str
    eligible: bool
    action: ActionType
    reason_code: str
    triggered_rules: list[str] = field(default_factory=list)
    risk_score: Optional[float] = None


class PolicyEngine:
    """
    Evaluates all policy rules for each account.

    Usage
    -----
    engine = PolicyEngine(rules=DEFAULT_RULES)
    results = engine.evaluate_batch(df)
    """

    def __init__(self, rules: list[PolicyRule] | None = None, version: str = "1.0"):
        self.rules   = rules if rules is not None else DEFAULT_RULES
        self.version = version

    def evaluate_row(self, row: dict) -> PolicyResult:
        triggered = [r for r in self.rules if r.applies(row)]
        hard_blocks = [r for r in triggered if r.hard_constraint]

        if hard_blocks:
            # Most restrictive hard constraint wins
            r = hard_blocks[0]
            return PolicyResult(
                account_no=str(row.get("account_no", "")),
                eligible=False,
                action=r.action,
                reason_code=r.reason_code,
                triggered_rules=[r.rule_id for r in hard_blocks],
            )

        soft_blocks = [r for r in triggered if not r.hard_constraint]
        if soft_blocks:
            r = soft_blocks[0]
            return PolicyResult(
                account_no=str(row.get("account_no", "")),
                eligible=True,
                action=r.action,
                reason_code=r.reason_code,
                triggered_rules=[r.rule_id for r in soft_blocks],
            )

        # No rules triggered → eligible for standard collection
        return PolicyResult(
            account_no=str(row.get("account_no", "")),
            eligible=True,
            action=ActionType.FIELD_COLLECTION,
            reason_code="ELIGIBLE",
        )

    def evaluate_batch(self, df: pd.DataFrame) -> pd.DataFrame:
        """
        Evaluate all accounts. Returns a dataframe with eligibility columns added.

        Returns
        -------
        df with columns: eligible, intervention_action, reason_code, triggered_rules
        """
        results = [self.evaluate_row(row) for row in df.to_dict("records")]
        result_df = pd.DataFrame([{
            "account_no":          r.account_no,
            "eligible":            r.eligible,
            "intervention_action": r.action.value,
            "reason_code":         r.reason_code,
            "triggered_rules":     "|".join(r.triggered_rules) if r.triggered_rules else "",
        } for r in results])

        df = df.copy()
        df = df.merge(result_df, on="account_no", how="left")

        # Summary
        n_blocked = (~result_df["eligible"]).sum()
        n_review  = (result_df["intervention_action"] == ActionType.MANUAL_REVIEW.value).sum()
        print(f"  [POLICY] {len(df):,} accounts — "
              f"{n_blocked:,} hard-blocked  |  {n_review:,} manual review  |  "
              f"{len(df)-n_blocked-n_review:,} eligible")
        return df

    def policy_simulation(self, df: pd.DataFrame) -> dict:
        """
        Summarize what the policy layer does without changing data.
        For transparency and audit trail.
        """
        results = self.evaluate_batch(df.copy())
        action_counts = results["intervention_action"].value_counts().to_dict()
        reason_counts = results["reason_code"].value_counts().to_dict()
        return {
            "total_accounts":    len(results),
            "eligible_accounts": int(results["eligible"].sum()),
            "blocked_accounts":  int((~results["eligible"]).sum()),
            "by_action":         action_counts,
            "by_reason":         reason_counts,
            "pending_compliance_rules": PENDING_COMPLIANCE_RULES,
        }
