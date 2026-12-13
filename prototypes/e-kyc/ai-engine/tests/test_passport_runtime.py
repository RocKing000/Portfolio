"""Owner rules for the two passport pages, on synthetic OCR lines (no real documents, no accuracy claim)."""
import json
from dataclasses import asdict
from datetime import date

import pytest

from modules.ocr.pipeline import MANUAL_REVIEW, PROCEED
from modules.ocr.synthetic import MRZ_LINES, TEST_OLD_PASSPORT, TEST_PASSPORT, document_lines
from tests.test_extraction import field, run

TODAY = date(2026, 12, 10)
FRONT = document_lines("PASSPORT")
BACK = document_lines("PASSPORT", side="BACK")
VIZ_ONLY = FRONT[:-2]


def go(front=FRONT, back=BACK, **kw):
    return run(front, hint="PASSPORT", back=back, today=TODAY, **kw)


def without(lines, label):
    i = lines.index(label)
    return lines[:i] + lines[i + 2:]


def swap(lines, old, new):
    return [new if t == old else t for t in lines]


def test_both_pages_agreeing_sources_keep_both_candidates_and_await_a_person_for_the_page_link():
    r = go()
    assert r.recommended_action == MANUAL_REVIEW and r.review_reasons == ["ADDRESS_PAGE_LINK_UNAVAILABLE"], (r.review_reasons, r.warnings)
    number = field(r, "passportNumber")
    assert (number.status, number.source, number.reconciliation) == ("USABLE", "VIZ_AND_MRZ", "AGREEMENT")
    assert [c["source"] for c in number.candidates] == ["VIZ", "MRZ"]
    assert field(r, "address").side == "BACK" and field(r, "previousPassportNumber").value == TEST_OLD_PASSPORT
    assert MRZ_LINES[1] not in json.dumps(asdict(r))  # raw MRZ lines are not part of a result without includeText


def test_single_source_from_the_mrz_is_accepted_and_labelled():
    r = go(without(FRONT, "Passport No."))
    f = field(r, "passportNumber")
    assert (f.value, f.status, f.source, f.reconciliation) == (TEST_PASSPORT, "USABLE", "MRZ", "SINGLE_SOURCE_MRZ")
    assert r.recommended_action == MANUAL_REVIEW and r.review_reasons == ["ADDRESS_PAGE_LINK_UNAVAILABLE"]


def test_single_source_from_the_viz_is_accepted_and_labelled():
    r = go(VIZ_ONLY)
    f = field(r, "passportNumber")
    assert (f.value, f.source, f.reconciliation) == (TEST_PASSPORT, "VIZ", "SINGLE_SOURCE_VIZ")
    assert field(r, "mrzStatus").value == "NOT_READ" and "MRZ_NOT_READ" in r.review_reasons
    assert r.recommended_action == MANUAL_REVIEW


def test_conflicting_usable_sources_go_to_review_with_no_preferred_value():
    r = go(swap(FRONT, TEST_PASSPORT, "T9876549"))
    f = field(r, "passportNumber")
    assert f.value is None and (f.status, f.reconciliation) == ("AMBIGUOUS", "CONFLICT")
    assert {c["value"] for c in f.candidates} == {"T9876549", TEST_PASSPORT}
    assert r.recommended_action == MANUAL_REVIEW and "PASSPORTNUMBER_VIZ_MRZ_CONFLICT" in r.review_reasons


def test_neither_source_is_unavailable_and_goes_to_review():
    r = go(without(VIZ_ONLY, "Passport No."))
    f = field(r, "passportNumber")
    assert f.value is None and f.status == "UNAVAILABLE" and r.recommended_action == MANUAL_REVIEW


def test_a_look_alike_character_is_not_repaired():
    r = go(swap(VIZ_ONLY, TEST_PASSPORT, "T98765O3"))
    f = field(r, "passportNumber")
    assert f.value == "T98765O3" and f.status == "AMBIGUOUS" and r.recommended_action == MANUAL_REVIEW


def test_a_missing_address_page_leaves_the_address_unavailable_for_review():
    r = go(back=None)
    assert field(r, "address").status == "UNAVAILABLE" and r.recommended_action == MANUAL_REVIEW
    assert "ADDRESS_PAGE_NOT_PROVIDED" in r.warnings


def test_missing_optional_fields_are_noted_and_do_not_block():
    r = go(back=without(BACK, "Name of Spouse"))
    assert r.recommended_action == MANUAL_REVIEW and r.review_reasons == ["ADDRESS_PAGE_LINK_UNAVAILABLE"] and "SPOUSENAME_UNAVAILABLE" in r.field_notes


@pytest.mark.parametrize("label", ["Date of Birth", "Date of Expiry"])
def test_an_mrz_only_date_keeps_provenance(label):
    r = go(without(FRONT, label))
    f = field(r, {"Date of Birth": "dateOfBirth", "Date of Expiry": "dateOfExpiry"}[label])
    assert f.source == "MRZ" and f.status == "USABLE" and len(f.value) == 10
