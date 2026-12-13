"""P0 containment: what cannot be established goes to a person. Synthetic OCR lines only; no accuracy or authenticity claim."""
import base64

import pytest
from fastapi.testclient import TestClient

from main import app
from modules.capture_check import check_document
from modules.field_extraction.classify import is_address_page
from modules.ocr.engines import OcrOutput
from modules.ocr.pipeline import MANUAL_REVIEW, PROCEED, RETRY
from modules.ocr.service import get_ocr_service
from modules.ocr.synthetic import MRZ_LINES, TEST_OLD_PASSPORT, TEST_PAN, TEST_PASSPORT, document_lines
from tests.fixtures.synthetic_cards import card_bytes
from tests.test_extraction import field, lines, run
from tests.test_passport_runtime import BACK, FRONT, VIZ_ONLY, go, swap, without

LINK, NOT_IDENTIFIED, NOT_PROVIDED = ("ADDRESS_PAGE_LINK_UNAVAILABLE", "ADDRESS_PAGE_NOT_IDENTIFIED", "ADDRESS_PAGE_NOT_PROVIDED")
PAN_HELD = "PAN_STRUCTURE_NOT_ESTABLISHED"
UTILITY_BILL = ["TESTCITY POWER DISTRIBUTION", "Electricity Bill", "Consumer Name SAMPLE PERSON", "Address",
                "12 DEMO STREET, SAMPLE NAGAR", "TESTCITY 400001", "Amount Due 100.00"]


# MRZ: every unestablished case is explicit and goes to a person. Valid check digits are never a claim of authenticity.
def _damaged(position: int) -> list[str]:
    """The front page with one check digit of MRZ line 2 changed."""
    digit = MRZ_LINES[1][position]
    bad = MRZ_LINES[1][:position] + str((int(digit) + 1) % 10) + MRZ_LINES[1][position + 1:]
    return swap(FRONT, MRZ_LINES[1], bad)


@pytest.mark.parametrize("position", [9, 19, 27, 43], ids=["passport number", "date of birth", "date of expiry", "composite"])
def test_an_invalid_check_digit_is_failed_and_reviewed_without_repair(position):
    r = go(_damaged(position))
    assert field(r, "mrzStatus").value == "CHECK_DIGITS_FAILED"
    assert r.recommended_action == MANUAL_REVIEW and "MRZ_CHECKSUM_FAILED" in r.review_reasons
    assert field(r, "passportNumber").value in (TEST_PASSPORT, None)  # printed value kept or withheld, never substituted


@pytest.mark.parametrize("old,new,reason", [
    (TEST_PASSPORT, "T9876549", "PASSPORTNUMBER_VIZ_MRZ_CONFLICT"),
    ("14/08/1990", "15/08/1990", "DATEOFBIRTH_VIZ_MRZ_CONFLICT"),
])
def test_a_visual_and_mrz_conflict_stays_a_conflict(old, new, reason):
    r = go(swap(FRONT, old, new))
    assert r.recommended_action == MANUAL_REVIEW and reason in r.review_reasons


@pytest.mark.parametrize("front", [VIZ_ONLY, VIZ_ONLY + ["P<IND<<<<<<"]], ids=["missing", "unreadable"])
def test_a_missing_or_unreadable_mrz_is_inconclusive_and_reviewed(front):
    r = go(front)
    assert field(r, "mrzStatus").value == "NOT_READ"
    assert r.recommended_action == MANUAL_REVIEW and "MRZ_NOT_READ" in r.review_reasons


def test_a_valid_mrz_without_printed_values_is_labelled_and_still_not_approved_for_proceed():
    r = go(["REPUBLIC OF INDIA", "Type P", MRZ_LINES[0], MRZ_LINES[1]])
    assert field(r, "passportNumber").source == "MRZ" and r.recommended_action != PROCEED


def test_neither_source_usable_is_not_filled_in():
    r = go(["REPUBLIC OF INDIA", "Type P", "Passport"])
    assert r.recommended_action != PROCEED
    assert all(f.value is None for f in r.fields if f.name == "passportNumber")


# Address page
def test_a_recognised_address_page_is_still_not_linked_to_the_data_page():
    assert is_address_page(BACK)
    r = go()
    assert r.recommended_action == MANUAL_REVIEW and r.review_reasons == [LINK]


@pytest.mark.parametrize("back", [
    UTILITY_BILL,
    document_lines("AADHAAR", side="BACK"),
    document_lines("PAN"),
    ["Address", "12 DEMO STREET"],
    ["~~~", "###"],
], ids=["electricity bill", "Aadhaar back", "unrelated second page", "the word address alone", "unreadable"])
def test_another_page_in_the_second_position_is_not_an_address_page(back):
    assert not is_address_page(back)
    r = go(back=back)
    assert r.recommended_action != PROCEED and NOT_IDENTIFIED in r.review_reasons and LINK not in r.review_reasons


def test_a_missing_address_page_is_held():
    r = go(back=None)
    assert r.recommended_action == MANUAL_REVIEW and NOT_PROVIDED in r.review_reasons


def test_conflicting_passport_information_on_the_address_page_is_not_linked():
    r = go(back=swap(BACK, TEST_OLD_PASSPORT, "K1112223"))
    assert r.recommended_action == MANUAL_REVIEW and LINK in r.review_reasons


# PAN: wording and a well-shaped number never make a PAN card
@pytest.mark.parametrize("texts", [
    ["INCOME TAX DEPARTMENT", "Permanent Account Number", TEST_PAN],
    ["Offer letter", "Quote your Permanent Account Number", TEST_PAN, "Income Tax Department"],
    [TEST_PAN, "INCOME TAX DEPARTMENT"],
    document_lines("PAN"),
], ids=["wording on a blank page", "unrelated document", "number without structure", "complete synthetic card"])
def test_pan_like_text_is_never_enough_to_proceed(texts):
    r = run(texts, hint="PAN")
    assert r.recommended_action != PROCEED
    if r.document_type == "PAN":
        assert PAN_HELD in r.review_reasons


def test_missing_mandatory_pan_fields_never_pass():
    r = run(["INCOME TAX DEPARTMENT", "Permanent Account Number", TEST_PAN], hint="PAN")
    assert r.recommended_action in (RETRY, MANUAL_REVIEW)
    assert any(f.required and f.value is None for f in r.fields)


def test_an_unreadable_pan_image_is_not_accepted():
    r = run(["~~", "##"], hint="PAN")
    assert r.recommended_action == RETRY and r.document_type is None


# Mocks are simulated, whatever they say happened
@pytest.mark.parametrize("path,extra", [
    ("/api/v1/document/detect", {}),
    ("/api/v1/document/classify", {}),
    ("/api/v1/document/qr", {"documentType": "AADHAAR", "side": "BACK"}),
    ("/api/v1/document/fraud", {"documentType": "PAN"}),
])
def test_mock_document_results_are_marked_simulated(path, extra, monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")  # QR and fraud mocks exist only in this mode (D7)
    image = {"contentBase64": base64.b64encode(card_bytes("PAN")).decode(), "contentType": "image/jpeg"}
    r = TestClient(app).post(path, json={"image": image, "scenario": "SUCCESS", **extra})
    assert r.status_code == 200
    assert r.json()["isMock"] is True and r.json()["status"] == "SIMULATED"


# Capture time
class _Reads:
    def __init__(self, texts):
        self.texts = texts

    def recognise(self, image, **_):
        return OcrOutput(lines(self.texts, 0.97), 1)


@pytest.mark.parametrize("texts,issues", [
    (BACK, []),
    (UTILITY_BILL, ["WRONG_PAGE"]),
    (document_lines("AADHAAR", side="BACK"), ["WRONG_PAGE"]),
])
def test_capture_accepts_only_a_passport_address_page_as_the_second_page(texts, issues):
    result = check_document(card_bytes("PASSPORT", "BACK"), _Reads(texts), get_ocr_service().catalogue,
                            expected_type="PASSPORT", primary_side=False)
    assert result.issues == issues


# The "Given Name(s)" label, printed on one line with its value
def test_given_names_after_the_bracketed_label_are_read_without_the_bracket():
    front = [t for t in FRONT if t not in ("Given Name(s)", "SAMPLE PERSON")]
    front.insert(front.index("Nationality"), "Given Name(s): SAMPLE PERSON")
    f = field(go(front), "givenNames")
    assert f.value == "SAMPLE PERSON" and [c["value"] for c in f.candidates] == ["SAMPLE PERSON", "SAMPLE PERSON"]
