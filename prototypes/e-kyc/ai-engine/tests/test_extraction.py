"""Catalogue, classification, label matching, extractors and pipeline decisions, on constructed OCR lines."""
from __future__ import annotations

from tests.logscan import emitted_text

import io
import json
import re
from dataclasses import asdict

import pytest
from PIL import Image

from modules.catalogue import CatalogueError, load_catalogue, parse_catalogue
from modules.field_extraction.classify import classify
from modules.field_extraction.text import Lines, find_date, fix_by_shape, match_label
from modules.ocr.engines import MockOcrEngine, OcrLine
from modules.ocr.pipeline import MANUAL_REVIEW, PROCEED, RETRY, SideInput, analyse
from modules.ocr.synthetic import MRZ_LINES, TEST_AADHAAR, TEST_DL, TEST_EPIC, TEST_PAN, TEST_PASSPORT, document_lines

CAT = load_catalogue()


def _png() -> bytes:
    buf = io.BytesIO()
    Image.new("RGB", (800, 500), (210, 210, 210)).save(buf, "PNG")
    return buf.getvalue()


IMG = _png()


def lines(texts: list[str], score: float = 0.97) -> list[OcrLine]:
    return [OcrLine(t, score, 40, 40 + i * 50, 40 + 18 * len(t), 80 + i * 50) for i, t in enumerate(texts)]


def run(texts: list[str], hint=None, score=0.97, back: list[str] | None = None, today=None):
    sides = [SideInput("FRONT", IMG)]
    if back is not None:
        sides.append(SideInput("BACK", IMG))

    class TwoSided(MockOcrEngine):
        def recognise(self, image, *, hint=None, scenario="AUTO", side="FRONT"):
            from modules.ocr.engines import OcrOutput
            return OcrOutput(lines(texts if side == "FRONT" else back, score), 1)

    return analyse(sides, TwoSided(), CAT, hint=hint, today=today)


def field(result, name):
    return next(f for f in result.fields if f.name == name)


# catalogue
def test_catalogue_defines_five_types_each_with_one_primary_identifier():
    assert set(CAT.documents) == {"AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID"}
    for spec in CAT.documents.values():
        assert [f.name for f in spec.fields if f.sensitivity == "PRIMARY_IDENTIFIER"] == [spec.primary_identifier]
    assert CAT.version.startswith("IND-DOCS-")


def test_catalogue_rejects_unknown_validator_and_bad_thresholds():
    raw = {"version": "x", "thresholds": {"high": 0.8, "low": 0.6}, "classification": {"minScore": 1, "strongScore": 2},
           "documents": {"T": {"displayName": "T", "primaryIdentifier": "n", "classification": {},
                               "fields": [{"name": "n", "label": "n", "type": "identifier", "validator": "nope",
                                           "sensitivity": "PRIMARY_IDENTIFIER"}]}}}
    with pytest.raises(CatalogueError):
        parse_catalogue(raw)
    raw["documents"]["T"]["fields"][0]["validator"] = "pan"
    raw["thresholds"] = {"high": 0.5, "low": 0.6}
    with pytest.raises(CatalogueError):
        parse_catalogue(raw)


# text helpers
def test_label_matching_distinguishes_similar_labels():
    assert match_label("Name", ["NAME"]) == ""
    assert match_label("Name: SAMPLE PERSON", ["NAME"]) == "SAMPLE PERSON"
    assert match_label("Father's Name", ["NAME"]) is None            # a different label
    assert match_label("Father's Name: X", ["FATHERS NAME"]) == "X"
    assert match_label("नाम / Name", ["NAME"]) == ""                  # bilingual prefix ending in '/'
    assert match_label("DOB:14/08/1990", ["DOB"]) == "14/08/1990"


def test_ocr_confusion_repair_by_position():
    assert fix_by_shape("ABCPD1Z34E", "AAAAA9999A") == "ABCPD1234E"
    assert fix_by_shape("A8CPD1234E", "AAAAA9999A") == "ABCPD1234E"
    assert fix_by_shape("ABCPD12#4E", "AAAAA9999A") is None
    assert fix_by_shape("ABC", "AAAA") is None


def test_dates_are_parsed_and_impossible_dates_rejected():
    assert find_date("DOB: 14/08/1990") == "1990-08-14"
    assert find_date("14-08-1990") == "1990-08-14"
    assert find_date("14.O8.1990") == "1990-08-14"   # O misread for 0
    assert find_date("31/02/1990") is None
    assert find_date("no date") is None


def test_label_value_below_uses_geometry_for_columns():
    # Two label columns on one row, values underneath: each label must get its own column's value.
    ls = [OcrLine("Nationality", 1, 300, 100, 420, 120), OcrLine("Date of Birth", 1, 600, 100, 740, 120),
          OcrLine("INDIAN", 1, 300, 130, 390, 160), OcrLine("14/08/1990", 1, 600, 130, 740, 160)]
    lx = Lines(ls, ["NATIONALITY", "DATE OF BIRTH"])
    assert lx.value_for(["NATIONALITY"])[0] == "INDIAN"
    assert lx.value_for(["DATE OF BIRTH"])[0] == "14/08/1990"


# classification
@pytest.mark.parametrize("doc", ["AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID"])
def test_classification_of_each_type(doc):
    c = classify(document_lines(doc), CAT)
    assert c.document_type == doc and c.confidence >= 0.6


def test_unrelated_text_is_unsupported():
    assert classify(["SAMPLE SHOP RECEIPT", "THANK YOU"], CAT).document_type is None


# Aadhaar rules
def test_masked_aadhaar_keeps_only_visible_digits():
    r = run(document_lines("AADHAAR"), hint="AADHAAR")
    f = field(r, "aadhaarNumber")
    assert f.value == "XXXXXXXX" + TEST_AADHAAR[-4:] and f.validation_code == "MASKED_AADHAAR"
    assert field(r, "aadhaarFormat").value == "MASKED"
    assert r.recommended_action == MANUAL_REVIEW and r.review_reasons == ["AADHAAR_BACK_NOT_PROVIDED"]


def test_full_aadhaar_is_checked_then_reduced_to_last_four_and_sent_to_review():
    r = run(document_lines("AADHAAR", aadhaar_masked=False), hint="AADHAAR")
    f = field(r, "aadhaarNumber")
    assert f.value == "XXXXXXXX" + TEST_AADHAAR[-4:]
    assert (f.validation_status, f.validation_code) == ("VALID", "AADHAAR_VERHOEFF_OK")
    assert field(r, "aadhaarFormat").value == "FULL_NUMBER_VISIBLE"
    assert "FULL_AADHAAR_VISIBLE" in r.warnings and "FULL_AADHAAR_VISIBLE" in r.review_reasons
    assert r.recommended_action == MANUAL_REVIEW
    blob = json.dumps(asdict(r))
    assert TEST_AADHAAR not in blob and TEST_AADHAAR[:8] not in blob.replace(" ", "")


def test_full_aadhaar_with_bad_checksum_goes_to_review_without_exposing_digits():
    bad = TEST_AADHAAR[:11] + str((int(TEST_AADHAAR[11]) + 1) % 10)
    texts = document_lines("AADHAAR")
    texts[4] = f"{bad[:4]} {bad[4:8]} {bad[8:]}"
    r = run(texts, hint="AADHAAR")
    assert field(r, "aadhaarNumber").validation_status == "CHECKSUM_FAILED"
    assert r.recommended_action == MANUAL_REVIEW and "AADHAARNUMBER_CHECKSUM_FAILED" in r.review_reasons
    assert bad[:8] not in json.dumps(asdict(r))


def test_virtual_id_is_never_used_as_aadhaar_number():
    texts = ["GOVERNMENT OF INDIA", "SAMPLE PERSON", "DOB: 14/08/1990", "FEMALE", "VID : 9123 4567 8901 2345", "Aadhaar"]
    r = run(texts, hint="AADHAAR")
    assert "VID_IGNORED" in r.warnings
    assert field(r, "aadhaarNumber").value is None and r.recommended_action == MANUAL_REVIEW


def test_year_of_birth_satisfies_the_birth_group():
    texts = ["GOVERNMENT OF INDIA", "SAMPLE PERSON", "Year of Birth: 1990", "MALE", "XXXX XXXX 0124", "Aadhaar"]
    r = run(texts, hint="AADHAAR")
    assert field(r, "yearOfBirth").value == "1990"
    assert field(r, "dateOfBirth").validation_status == "NOT_APPLICABLE"
    assert r.recommended_action == MANUAL_REVIEW and r.review_reasons == ["AADHAAR_BACK_NOT_PROVIDED"]


# PAN / passport / DL / EPIC
def test_pan_old_layout_without_labels_is_positional_and_reviewed():
    r = run(["INCOME TAX DEPARTMENT", "GOVT. OF INDIA", "SAMPLE PERSON", "SAMPLE PARENT", "14/08/1990",
             "Permanent Account Number", TEST_PAN], hint="PAN")
    assert field(r, "panNumber").value == TEST_PAN
    assert field(r, "name").value == "SAMPLE PERSON" and field(r, "name").extraction_confidence == 0.6
    assert r.recommended_action == MANUAL_REVIEW and "NAME_MEDIUM_CONFIDENCE" in r.review_reasons


def test_missing_required_field_goes_to_human_review():
    texts = [t for t in document_lines("PAN") if t not in ("Date of Birth", "14/08/1990")]
    r = run(texts, hint="PAN")
    assert field(r, "dateOfBirth").validation_status == "MISSING"
    assert r.recommended_action == MANUAL_REVIEW and "DATEOFBIRTH_NOT_READ" in r.review_reasons


def test_low_and_medium_confidence_on_mandatory_fields_go_to_human_review():
    low = run(document_lines("PAN"), hint="PAN", score=0.5)
    assert low.recommended_action == MANUAL_REVIEW and field(low, "panNumber").status == "AMBIGUOUS"
    r = run(document_lines("PAN"), hint="PAN", score=0.7)
    assert r.recommended_action == MANUAL_REVIEW and field(r, "panNumber").band == "MEDIUM"


def test_passport_mrz_cross_check_mismatch_goes_to_review():
    texts = document_lines("PASSPORT")
    texts[texts.index(TEST_PASSPORT)] = "T9876549"
    r = run(texts, hint="PASSPORT")
    assert "MRZ_VISUAL_MISMATCH" in r.review_reasons and r.recommended_action == MANUAL_REVIEW


def test_passport_mrz_fills_missing_visual_fields_and_is_never_returned_raw():
    texts = [t for t in document_lines("PASSPORT") if t not in ("Passport No.", TEST_PASSPORT)]
    r = run(texts, hint="PASSPORT")
    assert field(r, "passportNumber").value == TEST_PASSPORT
    blob = json.dumps(asdict(r))
    assert MRZ_LINES[0] not in blob and MRZ_LINES[1] not in blob
    assert field(r, "mrzStatus").value == "CHECK_DIGITS_VALID"


def test_expired_passport_goes_to_review():
    from tests.fixtures.mrz import td3

    l1, l2 = td3("DEMO", "SAMPLE PERSON", TEST_PASSPORT, "900814", "F", "200731")
    texts = document_lines("PASSPORT")[:-2] + [l1, l2]
    texts[texts.index("31/07/2034")] = "31/07/2020"
    r = run(texts, hint="PASSPORT")
    assert field(r, "dateOfExpiry").validation_code == "DOCUMENT_EXPIRED"
    assert "DOCUMENT_EXPIRED" in r.review_reasons and r.recommended_action == MANUAL_REVIEW


def test_driving_licence_number_is_normalised_and_legacy_is_uncertain():
    r = run(document_lines("DRIVING_LICENSE"), hint="DRIVING_LICENSE")
    assert field(r, "licenceNumber").value == TEST_DL and r.recommended_action == PROCEED
    texts = ["Union of India", "Driving Licence", "DL No: MH12/A/2005/123456", "Name: SAMPLE PERSON", "DOB: 14/08/1990",
             "Valid Till: 14/03/2039"]  # validTill is required since R1
    r = run(texts, hint="DRIVING_LICENSE")
    assert field(r, "licenceNumber").validation_status == "UNCERTAIN"
    assert r.recommended_action == MANUAL_REVIEW


def test_voter_id_front_and_back_merge():
    r = run(document_lines("VOTER_ID"), hint="VOTER_ID", back=document_lines("VOTER_ID", side="BACK"))
    assert field(r, "epicNumber").value == TEST_EPIC
    assert field(r, "address").side == "BACK" and field(r, "epicNumber").side == "FRONT"


def test_hint_mismatch_uses_classified_type_and_reviews():
    r = run(document_lines("PAN"), hint="AADHAAR")
    assert r.document_type == "PAN" and "DOCUMENT_TYPE_MISMATCH" in r.review_reasons


def test_unsupported_document_and_no_text():
    r = run(["SAMPLE SHOP RECEIPT", "THANK YOU FOR VISITING"], hint="PAN")
    assert r.document_type is None and r.recommended_action == RETRY and "UNSUPPORTED_DOCUMENT" in r.retry_reasons
    r = run([], hint="PAN")
    assert r.recommended_action == RETRY and r.retry_reasons == ["TEXT_NOT_FOUND"]


def test_every_result_has_versions_thresholds_and_separate_confidences():
    r = run(document_lines("PAN"), hint="PAN")
    assert r.schema_version == "ocr-result/1.2" and r.catalogue_version == CAT.version
    assert r.thresholds == {"high": CAT.high, "low": CAT.low}
    for f in r.fields:
        assert 0 <= f.ocr_confidence <= 1 and 0 <= f.extraction_confidence <= 1
        assert f.band in ("HIGH", "MEDIUM", "LOW")


def test_pipeline_logs_contain_no_values(caplog):
    caplog.set_level("DEBUG")
    run(document_lines("AADHAAR", aadhaar_masked=False), hint="AADHAAR")
    run(document_lines("PAN"), hint="PAN")
    text = emitted_text(caplog.records)
    for secret in (TEST_AADHAAR, TEST_AADHAAR[-4:], TEST_PAN, "SAMPLE PERSON", "1990"):
        assert secret not in text
    assert re.search(r"document analysed", text)
