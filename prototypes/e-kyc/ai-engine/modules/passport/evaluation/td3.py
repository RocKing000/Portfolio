"""Evaluation of the deterministic fixtures against the EXISTING passport components (no contract is changed)."""
from __future__ import annotations

from datetime import date
from typing import Any

from .. import catalogue, comparison, decision, mrz
from ..datasets import td3_cases
from ..datasets.td3_cases import PERSON_SPLIT

STUB_LAYOUT = "HARNESS_LAYOUT_STUB"   # only to let the OTHER decision rules run in isolation; never a real layout


def _today() -> date:
    return date.fromisoformat(td3_cases.TODAY)


def _d(x) -> dict:
    return {} if x is None else {"iso": x.iso, "ambiguous": x.ambiguous, "valid_calendar": x.valid_calendar, "partial": x.partial,
                                   "candidates": list(x.candidates)}


def observe(case: dict) -> tuple[mrz.MrzResult, dict]:
    parse = mrz.parse_with_repairs if case["mode"] == "repair" else mrz.parse_td3
    res = parse(case["line1"], case["line2"], _today())
    obs: dict[str, Any] = {
        "status": res.status, "issues": list(res.issues), "checks": dict(res.checks), "all_checks_valid": res.all_checks_valid,
        "issuing_state": res.issuing_state, "document_number": res.document_number, "sex": res.sex, "nationality": res.nationality,
        "optional_data_present": res.optional_data_present, "birth": _d(res.birth), "expiry": _d(res.expiry),
        "repairs": [[r.line, r.position, r.original, r.proposed] for r in res.repairs],
    }
    if res.name:
        obs.update(surname=res.name.surname, given_names=res.name.given_names, name_maybe_truncated=res.name.maybe_truncated)
    return res, obs


def _compare_expect(obs: dict, expect: dict) -> list[str]:
    """Return mismatching expectation KEYS (never the values, which are identifiers)."""
    bad: list[str] = []
    for key, want in expect.items():
        if want is None:
            continue
        if key == "issues_include":
            if not all(w in obs["issues"] for w in want):
                bad.append("issues_include")
        elif key in ("birth", "expiry"):
            for k, v in want.items():
                if k == "candidates":
                    if sorted(obs[key].get(k, [])) != sorted(v):
                        bad.append(f"{key}.{k}")
                elif obs[key].get(k) != v:
                    bad.append(f"{key}.{k}")
        elif key == "decision":
            continue  # evaluated separately
        elif obs.get(key) != want:
            bad.append(key)
    return bad


def evaluate_case(case: dict) -> dict:
    res, obs = observe(case)
    bad = _compare_expect(obs, case["expect"])
    outcome_notes: dict[str, Any] = {}

    if case.get("expectComparison") is not None:
        strict = mrz.parse_td3(case["line1"], case["line2"], _today())
        cmp = comparison.compare(case["viz"], strict)
        got = {k: v.status for k, v in cmp.items()}
        for field, want in case["expectComparison"].items():
            if got.get(field) != want:
                bad.append(f"comparison.{field}")
        outcome_notes["comparison"] = got

    if case["expect"].get("decision"):
        extracted = {f: "x" for f in decision.REQUIRED_FIELDS}
        d = decision.decide(layout_profile=STUB_LAYOUT, extracted=extracted, mrz=res, comparisons={}, today=_today())
        outcome_notes["decision"] = d.outcome
        if d.outcome != case["expect"]["decision"]:
            bad.append("decision")
        if d.authenticity_assessed:
            bad.append("authenticity_assessed")

    if case.get("mustStayInvalidAfterRepair") and res.all_checks_valid:
        bad.append("repair_made_invalid_record_valid")

    if case["tier"] == "SYNTHETIC_INDIAN_FIELD_SEMANTICS":
        strict = mrz.parse_td3(case["line1"], case["line2"], _today())
        viz = case["viz"]
        cmps = comparison.compare(viz, strict)
        want = case["expectDecisionStub"]
        stub = decision.decide(layout_profile=STUB_LAYOUT, extracted=viz, mrz=strict, comparisons=cmps,
                               capture_issues=case.get("captureIssues", ()), today=_today())
        real_layout = catalogue.resolve_layout()
        real = decision.decide(layout_profile=real_layout, extracted=viz, mrz=strict, comparisons=cmps,
                               capture_issues=case.get("captureIssues", ()), today=_today())
        if stub.outcome != want["outcome"]:
            bad.append("decision.stub.outcome")
        if set(stub.reasons) != set(want["reasons"]):
            bad.append("decision.stub.reasons")
        want_real = "RECAPTURE_REQUIRED" if want["outcome"] == "RECAPTURE_REQUIRED" else "MANUAL_REVIEW_REQUIRED"
        if real.outcome != want_real:
            bad.append("decision.real.outcome")
        if want_real == "MANUAL_REVIEW_REQUIRED" and decision.UNSUPPORTED_LAYOUT not in real.reasons:
            bad.append("decision.real.layout_reason")
        if real.authenticity_assessed or stub.authenticity_assessed:
            bad.append("authenticity_assessed")
        outcome_notes.update(stub_outcome=stub.outcome, stub_reasons=sorted(stub.reasons), real_outcome=real.outcome)

    return {"id": case["id"], "family": case["family"], "tier": case["tier"], "split": PERSON_SPLIT[int(case["personSeed"][1:])],
            "personSeed": case["personSeed"], "passed": not bad, "mismatchedKeys": bad,
            "observed": {"status": obs["status"], "issues": obs["issues"], "checks": obs["checks"], "repairCount": len(obs["repairs"]),
                         "allChecksValid": obs["all_checks_valid"], **outcome_notes}}


def invariants(cases: list[dict]) -> dict:
    """Properties that must hold across ALL fixtures (acceptance: no silent repair, unresolved stays unresolved)."""
    strict_repairs = silent_gain = repair_made_valid = unresolved_resolved = 0
    for c in cases:
        strict = mrz.parse_td3(c["line1"], c["line2"], _today())
        if strict.repairs:
            strict_repairs += 1
        repaired = mrz.parse_with_repairs(c["line1"], c["line2"], _today())
        if repaired.all_checks_valid and not strict.all_checks_valid:
            if not repaired.repairs:
                silent_gain += 1
            if c.get("mustStayInvalidAfterRepair"):
                repair_made_valid += 1
        if c.get("expectComparison"):
            cmp = comparison.compare(c["viz"], strict)
            for f, want in c["expectComparison"].items():
                if want in ("UNRESOLVED_MAPPING", "MRZ_UNRELIABLE", "MRZ_UNAVAILABLE", "VIZ_MISSING") and cmp[f].status != want:
                    unresolved_resolved += 1
    return {"strictParsesWithRepairs": strict_repairs, "validityGainedWithoutListedRepair": silent_gain,
            "repairMadeKnownInvalidRecordValid": repair_made_valid, "unresolvedComparisonBecameResolved": unresolved_resolved}


def evaluate_all() -> dict:
    doc = td3_cases.load_fixtures()
    cases = doc["cases"]
    results = [evaluate_case(c) for c in cases]
    return {"fixtureSchema": doc["schema"], "today": doc["today"], "oracle": doc["oracle"], "results": results, "invariants": invariants(cases),
            "numberFormat": evaluate_number_format(doc["numberFormatCases"])}


def evaluate_number_format(cases: list[dict]) -> list[dict]:
    from modules.document_validation.validators import validate_passport_number
    out = []
    for c in cases:
        got = validate_passport_number(c["value"]).status == "VALID"
        out.append({"id": c["id"], "evidence": c["evidence"], "passed": got == c["projectRuleValid"]})
    return out
