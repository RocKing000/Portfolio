"""Synthetic evaluation of the cross-document rules.

    python -m modules.cross_document.evaluate

Every case is hand-written, visibly synthetic and labelled with the outcome a person would expect. The counts check that
the rules do what they were written to do; the cases were written alongside the rules, so they say nothing about error
rates on real documents.
"""
from __future__ import annotations

import json
from collections import Counter
from dataclasses import dataclass

from app.schemas.programme_contracts import CheckOutcome
from modules.cross_document.compare import DocumentInput, FieldInput, compare_documents

PASSED, FAILED = CheckOutcome.PASSED, CheckOutcome.FAILED
INCONCLUSIVE, UNSUPPORTED = CheckOutcome.INCONCLUSIVE, CheckOutcome.UNSUPPORTED

NAME, DOB = "TESTA SYNTHKUMAR SAMPLE", "1990-08-14"


@dataclass(frozen=True)
class Case:
    case_id: str
    category: str  # consistent | conflict | near_miss | missing | unsupported
    expected: CheckOutcome
    documents: tuple[DocumentInput, ...]


def doc(ref: str, document_type: str, **fields) -> DocumentInput:
    """A field given as a string is USABLE; as (value, status) it carries that status; None is unread."""
    inputs = []
    for name, v in fields.items():
        value, status = v if isinstance(v, tuple) else (v, "USABLE" if v is not None else "UNAVAILABLE")
        inputs.append(FieldInput(name, value, status))
    return DocumentInput(ref, document_type, tuple(inputs))


def _pan(name=NAME, dob=DOB, **more) -> DocumentInput:
    return doc("pan", "PAN", name=name, dateOfBirth=dob, **more)


def _aadhaar(name=NAME, dob=DOB, **more) -> DocumentInput:
    return doc("aadhaar", "AADHAAR", name=name, dateOfBirth=dob, **more)


def _passport(name=NAME, dob=DOB, **more) -> DocumentInput:
    return doc("passport", "PASSPORT", name=name, dateOfBirth=dob, **more)


def _dl(name=NAME, dob=DOB, **more) -> DocumentInput:
    return doc("dl", "DRIVING_LICENSE", name=name, dateOfBirth=dob, **more)


def _voter(name=NAME, dob=DOB, **more) -> DocumentInput:
    return doc("voter", "VOTER_ID", name=name, dateOfBirth=dob, **more)


def cases() -> list[Case]:
    out: list[Case] = []

    def add(case_id: str, category: str, expected: CheckOutcome, *documents: DocumentInput) -> None:
        out.append(Case(case_id, category, expected, documents))

    # consistent
    add("same_two", "consistent", PASSED, _pan(), _aadhaar())
    add("same_three", "consistent", PASSED, _pan(), _aadhaar(), _passport())
    add("case_and_punctuation", "consistent", PASSED, _pan("Testa  Synthkumar. Sample"), _aadhaar())
    add("apostrophe", "consistent", PASSED, _pan("TESTA O'SAMPLE"), _aadhaar("TESTA OSAMPLE"))
    add("gender_codes", "consistent", PASSED, _passport(sex="F"), _aadhaar(gender="FEMALE"))
    add("father_both_stated", "consistent", PASSED, _pan(fatherName="PARENT SAMPLE"), _passport(fatherName="Parent Sample"))
    add("relative_unstated_matches_father", "consistent", PASSED, _dl(relativeName="PARENT SAMPLE"),
        _passport(fatherName="PARENT SAMPLE", motherName="MOTHER SAMPLE"))
    add("address_same", "consistent", PASSED, _aadhaar(address="12 DEMO STREET, TESTCITY 400001"),
        _dl(address="12 Demo Street Testcity 400001"))
    add("optional_missing_on_one", "consistent", PASSED, _pan(), _aadhaar(gender=None, address=None))

    # real conflicts
    add("different_person", "conflict", FAILED, _pan("OTHERA DIFFERENT"), _aadhaar())
    add("different_given_name", "conflict", FAILED, _pan("MOCKU SYNTHKUMAR SAMPLE"), _aadhaar())
    add("different_surname", "conflict", FAILED, _pan("TESTA PLACEHOLDER"), _aadhaar("TESTA SAMPLE"))
    add("dob_differs", "conflict", FAILED, _pan(dob="1991-08-14"), _aadhaar())
    add("dob_one_day", "conflict", FAILED, _pan(dob="1990-08-15"), _aadhaar())
    add("dob_day_month_swapped", "conflict", FAILED, _pan(dob="1990-03-04"), _aadhaar(dob="1990-04-03"))
    add("year_of_birth_differs", "conflict", FAILED, _pan(), doc("aadhaar", "AADHAAR", name=NAME, yearOfBirth="1989"))
    add("gender_differs", "conflict", FAILED, _passport(sex="M"), _aadhaar(gender="FEMALE"))
    add("father_differs", "conflict", FAILED, _pan(fatherName="PARENT SAMPLE"), _passport(fatherName="UNRELATED PERSONA"))
    add("third_document_differs", "conflict", FAILED, _pan(), _aadhaar(), _voter("OTHERA DIFFERENT"))
    add("conflict_beside_unread", "conflict", FAILED, _pan(dob=None), _aadhaar("OTHERA DIFFERENT"))

    # near misses: must never pass
    def near(case_id: str, a: DocumentInput, b: DocumentInput) -> None:
        add(case_id, "near_miss", INCONCLUSIVE, a, b)

    near("order", _pan("SAMPLE TESTA"), _aadhaar("TESTA SAMPLE"))
    near("spacing", _pan("TESTASYNTH SAMPLE"), _aadhaar("TESTA SYNTH SAMPLE"))
    near("initial", _pan("T SYNTHKUMAR SAMPLE"), _aadhaar())
    near("initials_with_periods", _pan("T.S. SAMPLE"), _aadhaar())
    near("initials_joined", _pan("TS SAMPLE"), _aadhaar())
    near("middle_missing", _pan("TESTA SAMPLE"), _aadhaar())
    near("single_name", _pan("TESTA"), _aadhaar("TESTA SAMPLE"))
    near("one_letter", _pan("TESTO SYNTHKUMAR SAMPLE"), _aadhaar())
    near("transposed_letters", _pan("TETSA SYNTHKUMAR SAMPLE"), _aadhaar())
    near("extra_letter", _pan("TESTAA SYNTHKUMAR SAMPLE"), _aadhaar())
    near("year_only", _pan(), doc("aadhaar", "AADHAAR", name=NAME, yearOfBirth="1990"))
    near("gender_unspecified", _passport(sex="X"), _aadhaar(gender="FEMALE"))
    near("address_moved", _aadhaar(address="12 DEMO STREET 400001"), _dl(address="99 OTHER ROAD 411001"))
    near("address_partial", _aadhaar(address="12 DEMO STREET TESTCITY 400001"), _dl(address="12 DEMO STREET"))
    near("relation_unstated_differs", _dl(relativeName="SPOUSE SAMPLE"), _pan(fatherName="PARENT SAMPLE"))
    near("father_initial", _pan(fatherName="P SAMPLE"), _passport(fatherName="PARENT SAMPLE"))
    near("name_ambiguous_same", _pan((NAME, "AMBIGUOUS")), _aadhaar())
    near("name_ambiguous_differs", _pan(("OTHERA DIFFERENT", "AMBIGUOUS")), _aadhaar())
    near("optional_ambiguous", _passport(sex=("M", "AMBIGUOUS")), _aadhaar(gender="FEMALE"))

    # missing or unreadable values
    def missing(case_id: str, *documents: DocumentInput) -> None:
        add(case_id, "missing", INCONCLUSIVE, *documents)

    missing("one_document", _pan())
    missing("no_documents")
    missing("name_unread", _pan(name=None), _aadhaar())
    missing("dob_unread", _pan(dob=None), _aadhaar())
    missing("dob_omitted", doc("pan", "PAN", name=NAME), _aadhaar())
    missing("third_dob_unread", _pan(), _aadhaar(), _voter(dob=None))
    missing("both_unread", _pan(None, None), _aadhaar(None, None))
    missing("name_with_digit", _pan("TE5TA SAMPLE"), _aadhaar("TESTA SAMPLE"))
    missing("name_not_latin", _pan("परीक्षण"), _aadhaar())
    missing("dob_not_iso", _pan(dob="14/08/1990"), _aadhaar())
    missing("dob_impossible", _pan(dob="1990-02-30"), _aadhaar(dob="1990-02-30"))

    # unsupported documents
    receipt = DocumentInput("other", "SHOP_RECEIPT", ())
    add("only_unsupported", "unsupported", UNSUPPORTED, receipt, DocumentInput("other2", "UNKNOWN", ()))
    add("one_supported", "unsupported", UNSUPPORTED, _pan(), receipt)
    add("unsupported_beside_two", "unsupported", INCONCLUSIVE, _pan(), _aadhaar(), receipt)
    add("unsupported_beside_conflict", "unsupported", FAILED, _pan("OTHERA DIFFERENT"), _aadhaar(), receipt)
    return out


def evaluate(all_cases: list[Case] | None = None) -> dict:
    all_cases = cases() if all_cases is None else all_cases
    mismatches, per_category, actual = [], Counter(), {}
    for c in all_cases:
        got = compare_documents(c.documents).outcome
        actual[c.case_id] = got
        per_category[c.category] += 1
        if got is not c.expected:
            mismatches.append({"case": c.case_id, "expected": c.expected.value, "actual": got.value})
    return {
        "synthetic": True,
        "cases": len(all_cases),
        "byCategory": dict(per_category),
        "falseConsistent": sum(1 for c in all_cases if actual[c.case_id] is PASSED and c.expected is not PASSED),
        "falseConflict": sum(1 for c in all_cases if actual[c.case_id] is FAILED and c.expected is not FAILED),
        "missedConflict": sum(1 for c in all_cases if actual[c.case_id] is not FAILED and c.expected is FAILED),
        "mismatches": mismatches,
    }


if __name__ == "__main__":
    print(json.dumps(evaluate(), indent=2))
