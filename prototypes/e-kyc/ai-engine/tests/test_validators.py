"""Format validators: Verhoeff, PAN, passport/MRZ (ICAO 9303), DL, EPIC, dates."""
from __future__ import annotations

from datetime import date, timedelta

import pytest

from modules.document_validation import validators as v
from modules.ocr.synthetic import MRZ_LINES, TEST_AADHAAR


# Verhoeff / Aadhaar
def test_verhoeff_known_values():
    # Classic published example: 236 -> check digit 3
    assert v.verhoeff_check_digit("236") == "3"
    assert v.verhoeff_valid("2363")
    assert not v.verhoeff_valid("2364")


def test_test_aadhaar_is_verhoeff_valid_and_every_single_digit_error_is_caught():
    assert v.validate_aadhaar(TEST_AADHAAR).status == v.VALID
    for i in range(12):
        for d in "0123456789":
            if d == TEST_AADHAAR[i]:
                continue
            mutated = TEST_AADHAAR[:i] + d + TEST_AADHAAR[i + 1:]
            assert v.validate_aadhaar(mutated).status != v.VALID


def test_aadhaar_adjacent_transpositions_are_caught():
    for i in range(11):
        if TEST_AADHAAR[i] == TEST_AADHAAR[i + 1]:
            continue
        t = TEST_AADHAAR[:i] + TEST_AADHAAR[i + 1] + TEST_AADHAAR[i] + TEST_AADHAAR[i + 2:]
        assert v.validate_aadhaar(t).status != v.VALID


@pytest.mark.parametrize("value,status", [
    ("123456789012", v.INVALID_FORMAT),   # cannot start with 0/1
    ("02345678901", v.INVALID_FORMAT),
    ("2345678901", v.INVALID_FORMAT),     # too short
    ("XXXXXXXX1234", v.VALID),           # masked: only visible digits
    ("XXXX1234", v.INVALID_FORMAT),
])
def test_aadhaar_formats(value, status):
    assert v.validate_aadhaar(value).status == status


# PAN
@pytest.mark.parametrize("value,status,code", [
    ("ABCPD1234E", v.VALID, "PAN_FORMAT_OK"),
    ("ABCCD1234E", v.VALID, "PAN_FORMAT_OK"),       # company
    ("ABCXD1234E", v.INVALID_FORMAT, "PAN_HOLDER_TYPE"),
    ("ABCPD12345", v.INVALID_FORMAT, "PAN_PATTERN"),
    ("abcpd1234e", v.INVALID_FORMAT, "PAN_PATTERN"),
    ("ABCPD1234", v.INVALID_FORMAT, "PAN_PATTERN"),
])
def test_pan(value, status, code):
    r = v.validate_pan(value)
    assert (r.status, r.code) == (status, code)


# passport / MRZ
def test_passport_number():
    assert v.validate_passport_number("T9876543").status == v.VALID
    assert v.validate_passport_number("98765432").status == v.INVALID_FORMAT
    assert v.validate_passport_number("TT876543").status == v.INVALID_FORMAT


def test_mrz_check_digit_icao_specimen():
    # ICAO Doc 9303 specimen (Utopia): document number L898902C3 -> 6, birth 740812 -> 2, expiry 120415 -> 9
    assert v.mrz_check_digit("L898902C3") == "6"
    assert v.mrz_check_digit("740812") == "2"
    assert v.mrz_check_digit("120415") == "9"


def test_parse_icao_specimen_td3():
    l1 = "P<UTOERIKSSON<<ANNA<MARIA<<<<<<<<<<<<<<<<<<<"
    l2 = "L898902C36UTO7408122F1204159ZE184226B<<<<<10"
    td3 = v.parse_td3(l1, l2)
    assert td3 is not None and td3.all_checks_valid
    assert (td3.surname, td3.given_names, td3.document_number) == ("ERIKSSON", "ANNA MARIA", "L898902C3")
    assert td3.birth_date == "1974-08-12" and td3.sex == "F"


def test_synthetic_mrz_is_valid_and_tampering_is_detected():
    td3 = v.parse_td3(*MRZ_LINES)
    assert td3 is not None and td3.all_checks_valid and td3.issuing_state == "IND"
    l2 = MRZ_LINES[1]
    tampered = l2[:2] + ("0" if l2[2] != "0" else "1") + l2[3:]
    assert not v.parse_td3(MRZ_LINES[0], tampered).checks["documentNumber"]


def test_parse_td3_rejects_wrong_length():
    assert v.parse_td3("P<IND", "X" * 44) is None


# DL / EPIC
@pytest.mark.parametrize("value,status", [
    ("MH1220190012345", v.VALID),
    ("ZZ1220190012345", v.UNCERTAIN),     # unknown state code
    ("MH1218900012345", v.UNCERTAIN),     # implausible year
    ("MH12A2005123456", v.UNCERTAIN),     # legacy / unknown layout
    ("12345", v.INVALID_FORMAT),
])
def test_driving_licence(value, status):
    assert v.validate_driving_licence(value).status == status


@pytest.mark.parametrize("value,status", [
    ("XYZ1234567", v.VALID),
    ("MH/12/123/456789", v.UNCERTAIN),
    ("XY12", v.INVALID_FORMAT),
])
def test_epic(value, status):
    assert v.validate_epic(value).status == status


# dates / names
def test_dates():
    assert v.validate_birth_date("1990-08-14").status == v.VALID
    assert v.validate_birth_date((date.today() + timedelta(days=1)).isoformat()).code == "DATE_IN_FUTURE"
    assert v.validate_birth_date("1850-01-01").code == "DATE_IMPLAUSIBLE"
    assert v.validate_birth_date("14/08/1990").code == "DATE_UNPARSEABLE"
    assert v.validate_expiry_date("2000-01-01").code == "DOCUMENT_EXPIRED"
    assert v.validate_expiry_date((date.today() + timedelta(days=30)).isoformat()).status == v.VALID
    assert v.validate_year_of_birth("1990").status == v.VALID
    assert v.validate_year_of_birth("2999").status == v.INVALID_FORMAT


def test_names():
    assert v.validate_name("SAMPLE PERSON").status == v.VALID
    assert v.validate_name("SAMPLE P3RSON").status == v.UNCERTAIN
