"""Extraction defects found on the synthetic corpus (synthetic text and geometry only)."""
from modules.catalogue import load_catalogue
from modules.field_extraction.extractors import extract_driving_licence, extract_pan
from modules.field_extraction.text import Lines
from modules.ocr.engines import OcrLine

CAT = load_catalogue()


def _lines(doc_type: str, *rows) -> Lines:
    spec = CAT.documents[doc_type]
    return Lines([OcrLine(t, 0.99, x0, y0, x1, y1) for t, x0, y0, x1, y1 in rows],
                 [a for f in spec.fields for a in f.aliases])


def _stacked(doc_type: str, *texts: str) -> Lines:
    return _lines(doc_type, *[(t, 10, 40 * i, 400, 40 * i + 24) for i, t in enumerate(texts)])


def test_licence_line_run_into_a_date_is_not_cut_to_a_plausible_number():
    ex = extract_driving_licence(_stacked("DRIVING_LICENSE", "DL No.", "MH12 201900123900/2025"), CAT.documents["DRIVING_LICENSE"])
    assert "licenceNumber" not in ex.fields  # not read on this side; another side or a person supplies it


def test_licence_followed_by_a_word_is_still_read():
    ex = extract_driving_licence(_stacked("DRIVING_LICENSE", "DL No: MH12 20190012345 (NT)"), CAT.documents["DRIVING_LICENSE"])
    assert ex.fields["licenceNumber"].value == "MH1220190012345"


def test_name_value_is_not_taken_from_past_the_next_label():
    # Skewed card: the holder's name sits level with its label, the father's name starts right under it.
    lines = _lines("PAN", ("Name", 390, 401, 462, 445), ("SAMPLE HOLDER", 397, 377, 668, 481),
                   ("Father's Name", 408, 458, 559, 526), ("SAMPLE PARENT", 416, 445, 735, 562))
    ex = extract_pan(lines, CAT.documents["PAN"])
    assert ex.fields["name"].value == "SAMPLE HOLDER"
    assert ex.fields["fatherName"].value == "SAMPLE PARENT"


def test_garbled_government_header_is_not_a_name():
    ex = extract_pan(_stacked("PAN", "INCOME TAX DEPARTMENT", "GOVT. OF WOIA", "SAMPLE HOLDER", "SAMPLE PARENT", "01/10/1997"),
                     CAT.documents["PAN"])
    assert (ex.fields["name"].value, ex.fields["fatherName"].value) == ("SAMPLE HOLDER", "SAMPLE PARENT")
