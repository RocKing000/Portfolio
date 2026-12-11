"""Fictitious, format-valid document content used by the mock OCR engine and the synthetic test fixtures.

Nothing here belongs to a real person. Identifiers are chosen to pass format checks (and the Verhoeff
check for the test Aadhaar number) so that the extraction and validation paths can be exercised end to end.
"""
from __future__ import annotations

from modules.document_validation.validators import mrz_check_digit, verhoeff_check_digit

TEST_AADHAAR = "23456789012" + verhoeff_check_digit("23456789012")
TEST_PAN = "ABCPD1234E"
TEST_PASSPORT = "T9876543"
TEST_DL = "MH1220190012345"
TEST_EPIC = "XYZ1234567"
TEST_VID = "9123 4567 8901 2345"
TEST_OLD_PASSPORT = "N1234567"
TEST_FILE_NUMBER = "MU1234567890123"

FULL_IDENTIFIERS = {
    "AADHAAR": TEST_AADHAAR,
    "PAN": TEST_PAN,
    "PASSPORT": TEST_PASSPORT,
    "DRIVING_LICENSE": TEST_DL,
    "VOTER_ID": TEST_EPIC,
}


def _mrz_td3(surname: str, given: str, number: str, dob: str, sex: str, expiry: str) -> tuple[str, str]:
    name = f"{surname.replace(' ', '<')}<<{given.replace(' ', '<')}"
    line1 = f"P<IND{name}".ljust(44, "<")[:44]
    num = number.ljust(9, "<")
    optional = "<" * 14
    body = f"{num}{mrz_check_digit(num)}IND{dob}{mrz_check_digit(dob)}{sex}{expiry}{mrz_check_digit(expiry)}"
    body += optional + mrz_check_digit(optional)
    composite = body[0:10] + body[13:20] + body[21:43]
    return line1, body + mrz_check_digit(composite)


MRZ_LINES = _mrz_td3("DEMO", "SAMPLE PERSON", TEST_PASSPORT, "900814", "F", "340731")


def document_lines(doc_type: str, *, aadhaar_masked: bool = True, side: str = "FRONT") -> list[str]:
    """Text lines in reading order, as they would appear on a simple card layout."""
    a = TEST_AADHAAR
    if doc_type == "AADHAAR":
        if side == "BACK":
            return ["Unique Identification Authority of India", "Address:", "S/O SAMPLE PARENT, 12 DEMO STREET,",
                    "SAMPLE NAGAR, TESTCITY, MAHARASHTRA 400001",
                    f"XXXX XXXX {a[-4:]}" if aadhaar_masked else f"{a[:4]} {a[4:8]} {a[8:]}"]
        return ["GOVERNMENT OF INDIA", "SAMPLE PERSON", "DOB: 14/08/1990", "FEMALE",
                f"XXXX XXXX {a[-4:]}" if aadhaar_masked else f"{a[:4]} {a[4:8]} {a[8:]}",
                "Mera Aadhaar, Meri Pehchan"]
    if doc_type == "PAN":
        return ["INCOME TAX DEPARTMENT", "GOVT. OF INDIA", "Permanent Account Number Card", TEST_PAN, "Name",
                "SAMPLE PERSON", "Father's Name", "SAMPLE PARENT", "Date of Birth", "14/08/1990"]
    if doc_type == "PASSPORT":
        if side == "BACK":
            return ["Name of Father / Legal Guardian", "SAMPLE PARENT", "Name of Mother", "SAMPLE MOTHER",
                    "Name of Spouse", "SAMPLE SPOUSE", "Address", "12 DEMO STREET, SAMPLE NAGAR,",
                    "TESTCITY, MAHARASHTRA 400001", "Old Passport No.", TEST_OLD_PASSPORT, "File No.", TEST_FILE_NUMBER]
        return ["REPUBLIC OF INDIA", "Type P", "Country Code IND", "Passport No.", TEST_PASSPORT, "Surname", "DEMO",
                "Given Name(s)", "SAMPLE PERSON", "Nationality", "INDIAN", "Sex", "F", "Date of Birth", "14/08/1990",
                "Place of Birth", "TESTCITY, MAHARASHTRA", "Place of Issue", "MUMBAI", "Date of Issue", "01/08/2024",
                "Date of Expiry", "31/07/2034", MRZ_LINES[0], MRZ_LINES[1]]
    if doc_type == "DRIVING_LICENSE":
        if side == "BACK":
            return ["Address:", "12 DEMO STREET, SAMPLE NAGAR,", "TESTCITY 411001", "COV: LMV MCWG",
                    "Issuing Authority: RTO TESTCITY"]
        return ["Union of India", "Maharashtra State Motor Driving Licence", f"DL No: {TEST_DL[:4]} {TEST_DL[4:]}",
                "DOI: 15/03/2019", "Valid Till: 14/03/2039 (NT)", "Name: SAMPLE PERSON", "S/D/W of: SAMPLE PARENT",
                "DOB: 14/08/1990"]
    if doc_type == "VOTER_ID":
        if side == "BACK":
            return ["Address:", "12 DEMO STREET, SAMPLE NAGAR,", "TESTCITY 400001", "Electoral Registration Officer"]
        return ["ELECTION COMMISSION OF INDIA", "ELECTOR PHOTO IDENTITY CARD", TEST_EPIC, "Elector's Name: SAMPLE PERSON",
                "Father's Name: SAMPLE PARENT", "Sex: Female", "Date of Birth: 14/08/1990"]
    return ["SAMPLE SHOP RECEIPT", "THANK YOU FOR VISITING"]
