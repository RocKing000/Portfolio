"""Regression tests for the OCR quality upgrade (2026-12-06): layouts, overlays, glare on white pages, QR."""
from __future__ import annotations

import numpy as np

from modules.catalogue import load_catalogue
from modules.field_extraction.extractors import EXTRACTORS
from modules.field_extraction.text import Lines
from modules.image_preprocessing.preprocess import glare_fraction
from modules.ocr.engines import OcrLine

CAT = load_catalogue()


def _lines(texts):
    ls = [OcrLine(t, 0.98, 40, 40 + i * 50, 40 + 18 * len(t), 80 + i * 50) for i, t in enumerate(texts)]
    spec = CAT.documents
    return ls, spec


def _extract(doc, texts):
    spec = CAT.documents[doc]
    ls, _ = _lines(texts)
    aliases = [a for f in spec.fields for a in f.aliases]
    return EXTRACTORS[doc](Lines(ls, aliases), spec)


def _value(ex, name):
    c = ex.fields.get(name)
    return c.value if c else None


def test_voter_id_relatives_name_label_is_read():
    ex = _extract("VOTER_ID", ["ELECTION COMMISSION OF INDIA", "ZZZ1234567", "Elector's Name", "ARUN TESTKAR",
                               "Relative's Name", "MOHAN TESTKAR", "Gender", "Male"])
    assert _value(ex, "relativeName") == "MOHAN TESTKAR"


def test_age_only_voter_card_does_not_invent_a_date_of_birth():
    ex = _extract("VOTER_ID", ["ELECTION COMMISSION OF INDIA", "ZZZ1234567", "Elector's Name", "ARUN TESTKAR",
                               "Age as on 01-01-2026", "44"])
    assert _value(ex, "dateOfBirth") is None


def test_address_stops_at_overlay_and_next_field_label():
    ex = _extract("VOTER_ID", ["Address:", "43 DEMO STREET, TEST NAGAR", "MISALGAON, TAMIL NADU 600001",
                               "SPECIMEN - SYNTHETIC TEST DOCUMENT - NOT A VALID DOCUMENT"])
    assert _value(ex, "address") == "43 DEMO STREET, TEST NAGAR MISALGAON, TAMIL NADU 600001"
    ex = _extract("DRIVING_LICENSE", ["Address", "90 DEMO STREET, SAMPLE NAGAR,", "SAMPLEGANJ 226001",
                                     "Date of First Issue", "02/10/2025"])
    assert "FIRST ISSUE" not in (_value(ex, "address") or "")


def test_specimen_overlay_is_never_a_name():
    ex = _extract("PAN", ["INCOME TAX DEPARTMENT", "ZZZPN1234K", "SPECIMEN", "ANITA MISALPUR", "SURESH MISALPUR", "12/05/1995"])
    assert _value(ex, "name") != "SPECIMEN"


def test_aadhaar_name_skips_address_and_relation_lines_above_the_date_of_birth():
    ex = _extract("AADHAAR", ["Government of India", "To", "ANITA MISALPUR", "S/O: SURESH MISALPUR", "48 DEMO STREET, SAMPLE NAGAR",
                              "MISALGAON, TAMIL NADU - 600001", "DOB: 12/05/1995", "Female", "XXXX XXXX 9506"])
    assert _value(ex, "name") == "ANITA MISALPUR"


def test_place_fields_need_three_letters():
    from datetime import date

    from modules.passport.runtime import extract_data_page

    ls, _ = _lines(["Place of Issue", "SP", "Place of Birth", "TESTCITY, MAHARASHTRA"])
    ex = extract_data_page(ls, CAT.documents["PASSPORT"], date(2026, 12, 10))
    assert _value(ex, "placeOfIssue") is None
    assert _value(ex, "placeOfBirth") == "TESTCITY, MAHARASHTRA"


def test_white_page_is_not_glare_but_a_glare_spot_on_a_coloured_card_is():
    white = np.full((500, 800, 3), 255, np.uint8)
    white[100:130, 100:400] = 20  # text
    assert glare_fraction(white) == 0.0
    card = np.full((500, 800, 3), (225, 235, 245), np.uint8)
    card[100:300, 200:500] = 255  # specular spot
    assert glare_fraction(card) > 0.05


def test_address_ignores_lines_far_left_of_the_address_block():
    ls = [OcrLine("Address:", 0.98, 334, 75, 440, 105), OcrLine("O3.O", 0.6, 62, 99, 140, 130),
          OcrLine("96 DEMO STREET, MISAL NAGAR,", 0.98, 335, 117, 700, 147), OcrLine("DEMOPUR, KARNATAKA 560001", 0.98, 338, 152, 700, 182),
          OcrLine("SPECIM", 0.5, 168, 252, 240, 280)]
    spec = CAT.documents["VOTER_ID"]
    ex = EXTRACTORS["VOTER_ID"](Lines(ls, [a for f in spec.fields for a in f.aliases]), spec)
    assert ex.fields["address"].value == "96 DEMO STREET, MISAL NAGAR, DEMOPUR, KARNATAKA 560001"
