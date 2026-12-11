"""Expected extraction results for the synthetic cards (front side unless noted)."""
from modules.ocr.synthetic import (TEST_AADHAAR, TEST_DL, TEST_EPIC, TEST_FILE_NUMBER, TEST_OLD_PASSPORT, TEST_PAN,
                                   TEST_PASSPORT)

EXPECTED: dict[str, dict[str, str]] = {
    "AADHAAR": {"aadhaarNumber": "XXXXXXXX" + TEST_AADHAAR[-4:], "name": "SAMPLE PERSON", "dateOfBirth": "1990-08-14",
                "gender": "FEMALE", "aadhaarFormat": "MASKED"},
    "PAN": {"panNumber": TEST_PAN, "name": "SAMPLE PERSON", "fatherName": "SAMPLE PARENT", "dateOfBirth": "1990-08-14"},
    "PASSPORT": {"passportNumber": TEST_PASSPORT, "surname": "DEMO", "givenNames": "SAMPLE PERSON",
                 "name": "SAMPLE PERSON DEMO", "nationality": "INDIAN", "sex": "F", "dateOfBirth": "1990-08-14",
                 "dateOfIssue": "2024-08-01", "dateOfExpiry": "2034-07-31", "placeOfIssue": "MUMBAI",
                 "mrzStatus": "CHECK_DIGITS_VALID"},
    "DRIVING_LICENSE": {"licenceNumber": TEST_DL, "name": "SAMPLE PERSON", "dateOfBirth": "1990-08-14",
                        "relativeName": "SAMPLE PARENT", "dateOfIssue": "2019-03-15", "validTill": "2039-03-14"},
    "VOTER_ID": {"epicNumber": TEST_EPIC, "name": "SAMPLE PERSON", "relativeName": "SAMPLE PARENT", "gender": "FEMALE",
                 "dateOfBirth": "1990-08-14"},
}

EXPECTED_BACK: dict[str, dict[str, str]] = {
    "AADHAAR": {"address": "S/O SAMPLE PARENT, 12 DEMO STREET, SAMPLE NAGAR, TESTCITY, MAHARASHTRA 400001"},
    "DRIVING_LICENSE": {"address": "12 DEMO STREET, SAMPLE NAGAR, TESTCITY 411001", "vehicleClasses": "LMV MCWG",
                        "issuingAuthority": "RTO TESTCITY"},
    "VOTER_ID": {"address": "12 DEMO STREET, SAMPLE NAGAR, TESTCITY 400001"},
    "PASSPORT": {"fatherName": "SAMPLE PARENT", "motherName": "SAMPLE MOTHER", "spouseName": "SAMPLE SPOUSE",
                 "address": "12 DEMO STREET, SAMPLE NAGAR, TESTCITY, MAHARASHTRA 400001",
                 "previousPassportNumber": TEST_OLD_PASSPORT, "fileNumber": TEST_FILE_NUMBER},
}


def normalise(v: str | None) -> str:
    """Comparison form: OCR often drops or adds spaces around punctuation."""
    return "".join(ch for ch in (v or "").upper() if ch.isalnum())
