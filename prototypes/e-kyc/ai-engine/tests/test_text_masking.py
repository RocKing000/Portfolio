"""Full-text masking. All numbers are synthetic."""
import pytest

from modules.ocr.engines import OcrLine
from modules.ocr.synthetic import MRZ_LINES, TEST_AADHAAR, TEST_FILE_NUMBER, TEST_PAN, TEST_PASSPORT
from modules.ocr.text_masking import MRZ_PLACEHOLDER, build_lines, mask_aadhaar_numbers, mask_identifiers

A = TEST_AADHAAR
SPACED = f"{A[:4]} {A[4:8]} {A[8:]}"


def build(texts, **kw):
    kw.setdefault("aadhaar_page", True)
    return build_lines([OcrLine(t, 0.97, 0, i * 50, 500, i * 50 + 40) for i, t in enumerate(texts)], 1000, 2000, **kw)


@pytest.mark.parametrize("printed", [SPACED, A, f"{A[:4]}-{A[4:8]}-{A[8:]}", SPACED.replace("0", "O"), f"UID:{SPACED}."])
def test_an_aadhaar_number_is_never_present_in_either_form(printed):
    for line in build([printed]):
        for value in (line.text, line.masked_text):
            compact = "".join(c for c in value if c.isalnum()).replace("O", "0")
            assert A not in compact and A[:8] not in compact
    assert A[-4:] in build([printed])[0].text


def test_virtual_id_is_removed_completely():
    out = build(["VID : 9123 4567 8901 2345"])[0].text
    assert "9123" not in out and "2345" not in out


def test_a_number_split_over_several_lines_cannot_be_reassembled():
    joined = " ".join(l.text for l in build([A[:4], A[4:8], A[8:]]))
    assert not any(part in joined for part in (A[:4], A[4:8]))


def test_dates_birth_year_and_pin_code_stay_readable_on_an_aadhaar_page():
    texts = ["DOB: 14/08/1990", "Year of Birth: 1990", "TESTCITY, MAHARASHTRA 400001", "SAMPLE PERSON"]
    assert [l.text for l in build(texts)] == texts


def test_a_page_that_says_aadhaar_is_treated_as_one_even_if_classified_otherwise():
    assert A[:4] not in " ".join(l.text for l in build(["AADHAAR", A[:4]], aadhaar_page=False))


def test_routine_view_masks_other_identifiers_and_replaces_mrz_lines():
    assert mask_identifiers(TEST_PAN).endswith(TEST_PAN[-4:]) and TEST_PAN not in mask_identifiers(f"PAN {TEST_PAN}")
    assert TEST_PASSPORT not in mask_identifiers(f"Passport No. {TEST_PASSPORT}")
    assert TEST_FILE_NUMBER not in mask_identifiers(TEST_FILE_NUMBER)
    assert [mask_identifiers(l) for l in MRZ_LINES] == [MRZ_PLACEHOLDER] * 2
    assert mask_identifiers("SAMPLE PERSON 14/08/1990") == "SAMPLE PERSON 14/08/1990"


def test_order_and_boxes_are_kept():
    out = build(["B", "A"], aadhaar_page=False)
    assert [(l.order, l.text) for l in out] == [(0, "B"), (1, "A")]
    assert out[0].box == (0.0, 0.0, 0.5, 0.02)
