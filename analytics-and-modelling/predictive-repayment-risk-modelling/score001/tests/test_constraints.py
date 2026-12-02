"""Unit tests for constraints.py policy layer."""

import numpy as np
import pandas as pd
import pytest

from score001.constraints import (
    ActionType,
    PolicyEngine,
    PolicyRule,
    PolicyResult,
    DEFAULT_RULES,
    ActionReversibility,
)
from .conftest import make_snapshot


def _row(**kwargs):
    base = {"account_no": "A001", "npa_flag": "N", "dpd": 30.0, "balance": 10000}
    base.update(kwargs)
    return base


class TestPolicyRuleApplication:
    def test_npa_hard_blocked(self):
        engine = PolicyEngine()
        r = engine.evaluate_row(_row(npa_flag="Y"))
        assert not r.eligible
        assert "C001" in r.triggered_rules

    def test_extreme_dpd_hard_blocked(self):
        engine = PolicyEngine()
        r = engine.evaluate_row(_row(dpd=900.0))
        assert not r.eligible
        assert "C003" in r.triggered_rules

    def test_null_dpd_hard_blocked(self):
        engine = PolicyEngine()
        r = engine.evaluate_row(_row(dpd=None))
        assert r.action == ActionType.MANUAL_REVIEW
        assert not r.eligible

    def test_zero_balance_soft_block_still_eligible(self):
        engine = PolicyEngine()
        r = engine.evaluate_row(_row(balance=0))
        # C002 is soft constraint — still eligible
        assert r.eligible
        assert r.action == ActionType.MANUAL_REVIEW

    def test_normal_account_eligible(self):
        engine = PolicyEngine()
        r = engine.evaluate_row(_row(dpd=30.0, balance=10000, npa_flag="N"))
        assert r.eligible
        assert r.action == ActionType.FIELD_COLLECTION
        assert r.reason_code == "ELIGIBLE"


class TestPolicyEngineHardConstraintPriority:
    def test_hard_constraint_wins_over_soft(self):
        """NPA (hard) + zero_balance (soft): hard wins."""
        engine = PolicyEngine()
        r = engine.evaluate_row(_row(npa_flag="Y", balance=0))
        assert not r.eligible
        assert r.reason_code == "NPA_SARFAESI_REQUIRED"


class TestEvaluateBatch:
    def test_batch_returns_all_accounts(self):
        df = make_snapshot(n=100)
        df["dpd"] = 30.0
        df["npa_flag"] = "N"
        engine = PolicyEngine()
        result = engine.evaluate_batch(df)
        assert len(result) == len(df)
        assert "eligible" in result.columns
        assert "intervention_action" in result.columns

    def test_npa_accounts_hard_blocked_in_batch(self):
        df = make_snapshot(n=100)
        df["dpd"] = 30.0
        df["npa_flag"] = "N"
        df.loc[0:9, "npa_flag"] = "Y"
        engine = PolicyEngine()
        result = engine.evaluate_batch(df)
        blocked = result[~result["eligible"]]
        assert len(blocked) == 10
        assert all(blocked["reason_code"] == "NPA_SARFAESI_REQUIRED")

    def test_simulation_counts_match(self):
        df = make_snapshot(n=100)
        df["dpd"] = 30.0
        df["npa_flag"] = "N"
        df.loc[0:4, "npa_flag"] = "Y"
        engine = PolicyEngine()
        sim = engine.policy_simulation(df)
        assert sim["blocked_accounts"] == 5
        assert sim["total_accounts"] == 100


class TestCustomRules:
    def test_custom_rule_overrides_default(self):
        def always_block(row): return True
        custom = PolicyRule(
            rule_id="CUSTOM",
            version="1.0",
            description="Block everything for testing.",
            condition=always_block,
            action=ActionType.TEMPORARILY_BLOCKED,
            reversibility=ActionReversibility.REVERSIBLE,
            reason_code="TEST_BLOCK",
            hard_constraint=True,
        )
        engine = PolicyEngine(rules=[custom])
        r = engine.evaluate_row(_row())
        assert not r.eligible
        assert r.reason_code == "TEST_BLOCK"

    def test_empty_rules_all_eligible(self):
        engine = PolicyEngine(rules=[])
        r = engine.evaluate_row(_row())
        assert r.eligible
        assert r.action == ActionType.FIELD_COLLECTION


class TestPendingComplianceRulesDocumented:
    def test_pending_rules_list_nonempty(self):
        from score001.constraints import PENDING_COMPLIANCE_RULES
        assert len(PENDING_COMPLIANCE_RULES) > 0, \
            "PENDING_COMPLIANCE_RULES should document unresolved compliance placeholders"
