"""The shared contracts: generated files are current, and the Python types accept the shared fixtures."""
import json
import subprocess
import sys
from pathlib import Path

import pytest
from pydantic import ValidationError

from app.schemas import programme_contracts as contracts

ROOT = Path(__file__).resolve().parents[2]
CATALOGUE = json.loads((ROOT / "shared" / "contracts" / "catalogue.json").read_text(encoding="utf-8"))
FIXTURES = json.loads((ROOT / "shared" / "contracts" / "fixtures.json").read_text(encoding="utf-8"))


def test_generated_files_match_the_catalogue():
    # Covers the C# and TypeScript files too, so a stale or hand-edited one fails here.
    result = subprocess.run([sys.executable, str(ROOT / "tools" / "contracts" / "generate.py"), "--check"],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stdout + result.stderr


def test_every_record_has_a_fixture():
    assert set(FIXTURES["records"]) == set(CATALOGUE["records"])
    assert FIXTURES["contractVersion"] == CATALOGUE["contractVersion"] == contracts.CONTRACT_VERSION


@pytest.mark.parametrize("name", sorted(CATALOGUE["records"]))
def test_fixture_round_trips(name):
    fixture = FIXTURES["records"][name]
    model = getattr(contracts, name).model_validate_json(json.dumps(fixture))
    written = json.loads(model.model_dump_json(by_alias=True, exclude_none=True))
    assert set(written) == set(fixture)


def test_unknown_members_and_outcomes_are_refused():
    good = FIXTURES["records"]["PadAssessment"]
    with pytest.raises(ValidationError):
        contracts.PadAssessment.model_validate({**good, "passed": True})
    with pytest.raises(ValidationError):
        contracts.PadAssessment.model_validate({**good, "outcome": "PASS"})


def test_only_an_authorized_decision_state_is_final():
    states = set(CATALOGUE["enums"]["CaseState"])
    final = set(CATALOGUE["conventions"]["finalDecisionStates"])
    assert final == {"APPROVED", "REJECTED"} <= states
    assert not final & {"EXPIRED", "INCOMPLETE", "PENDING_EXCEPTION"}


def test_legacy_statuses_map_fail_closed():
    for mapping in (CATALOGUE["legacyMappings"]["CheckStatus"], CATALOGUE["legacyMappings"]["AssessmentStatus"]):
        assert {old for old, new in mapping.items() if new == "PASSED"} <= {"PASS", "PASSED"}
        assert set(mapping.values()) <= set(CATALOGUE["enums"]["CheckOutcome"])
