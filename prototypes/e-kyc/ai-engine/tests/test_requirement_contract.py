"""Phase 5 stage 5: the analysis contract the per-requirement routing relies on (no engine or catalogue change)."""
from __future__ import annotations

from modules.ocr.pipeline import MANUAL_REVIEW, PROCEED, RETRY, analyse
from modules.ocr.synthetic import TEST_AADHAAR, TEST_PAN, document_lines
from tests.test_extraction import CAT, IMG, SideInput, field, run


def test_a_hint_never_changes_what_was_read_it_only_flags_the_mismatch():
    # A PAN card shown for an Aadhaar requirement: PAN fields are extracted, nothing is invented for Aadhaar.
    r = run(document_lines("PAN"), hint="AADHAAR")
    assert r.document_type == "PAN"
    assert "DOCUMENT_TYPE_MISMATCH" in r.review_reasons and "DOCUMENT_TYPE_MISMATCH" in r.warnings
    assert field(r, "panNumber").value == TEST_PAN
    assert all(f.name != "aadhaarNumber" for f in r.fields)
    assert r.recommended_action != PROCEED  # the caller must be able to refuse it as a different document


def test_matching_hint_has_no_mismatch_flag():
    r = run(document_lines("PAN"), hint="PAN")
    assert "DOCUMENT_TYPE_MISMATCH" not in r.warnings and r.review_reasons == ["PAN_STRUCTURE_NOT_ESTABLISHED"]


def test_front_only_aadhaar_does_not_report_back_side_fields():
    r = run(document_lines("AADHAAR"), hint="AADHAAR")
    assert all(f.side != "BACK" for f in r.fields if f.value is not None)
    assert len(r.sides) == 1


def test_two_sided_request_reports_each_side_and_keeps_the_identifier_masked():
    r = run(document_lines("AADHAAR"), hint="AADHAAR", back=document_lines("AADHAAR", side="BACK"))
    assert [s.side for s in r.sides] == ["FRONT", "BACK"]
    assert field(r, "aadhaarNumber").value == "XXXXXXXX" + TEST_AADHAAR[-4:]  # last four only, whatever the side


def test_an_unreadable_required_field_goes_to_human_review_never_silently_valid():
    texts = [t for t in document_lines("PAN") if "/" not in t]  # drop the date of birth line
    r = run(texts, hint="PAN")
    assert r.recommended_action == MANUAL_REVIEW
    assert any(f.name == "dateOfBirth" and f.value is None and f.validation_status in ("MISSING", "UNCERTAIN") for f in r.fields)


def test_unsupported_layout_is_a_retry_with_no_document_type():
    r = run(["HELLO WORLD", "NOT A DOCUMENT"], hint="PAN")
    assert r.document_type is None and r.recommended_action == RETRY and "UNSUPPORTED_DOCUMENT" in r.retry_reasons


def test_low_confidence_extraction_never_proceeds():
    r = run(document_lines("PAN"), hint="PAN", score=0.7)
    assert r.recommended_action in (RETRY, MANUAL_REVIEW)
