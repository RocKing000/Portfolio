"""Document-specific format validation.

These checks say whether a value is *well formed* (pattern, checksum, plausible date). They never say that a
document is genuine or that an identifier exists with its issuer. Validators are referenced by name from the
document catalogue so that document rules stay in one place.
"""
from __future__ import annotations

import re
from dataclasses import dataclass
from datetime import date
from typing import Callable, Optional

# Validation status values shared with the .NET contract.
VALID = "VALID"
INVALID_FORMAT = "INVALID_FORMAT"
CHECKSUM_FAILED = "CHECKSUM_FAILED"
UNCERTAIN = "UNCERTAIN"
MISSING = "MISSING"
NOT_APPLICABLE = "NOT_APPLICABLE"


@dataclass(frozen=True)
class Validation:
    status: str
    code: Optional[str] = None  # machine-readable reason, never contains the value


# Verhoeff (Aadhaar check digit)
_D = [
    [0, 1, 2, 3, 4, 5, 6, 7, 8, 9], [1, 2, 3, 4, 0, 6, 7, 8, 9, 5], [2, 3, 4, 0, 1, 7, 8, 9, 5, 6],
    [3, 4, 0, 1, 2, 8, 9, 5, 6, 7], [4, 0, 1, 2, 3, 9, 5, 6, 7, 8], [5, 9, 8, 7, 6, 0, 4, 3, 2, 1],
    [6, 5, 9, 8, 7, 1, 0, 4, 3, 2], [7, 6, 5, 9, 8, 2, 1, 0, 4, 3], [8, 7, 6, 5, 9, 3, 2, 1, 0, 4],
    [9, 8, 7, 6, 5, 4, 3, 2, 1, 0],
]
_P = [
    [0, 1, 2, 3, 4, 5, 6, 7, 8, 9], [1, 5, 7, 6, 2, 8, 3, 0, 9, 4], [5, 8, 0, 3, 7, 9, 6, 1, 4, 2],
    [8, 9, 1, 6, 0, 4, 3, 5, 2, 7], [9, 4, 5, 3, 1, 2, 6, 8, 7, 0], [4, 2, 8, 6, 5, 7, 3, 9, 0, 1],
    [2, 7, 9, 3, 8, 0, 6, 4, 1, 5], [7, 0, 4, 6, 9, 1, 3, 2, 5, 8],
]
_INV = [0, 4, 3, 2, 1, 5, 6, 7, 8, 9]


def verhoeff_valid(number: str) -> bool:
    c = 0
    for i, ch in enumerate(reversed(number)):
        c = _D[c][_P[i % 8][int(ch)]]
    return c == 0


def verhoeff_check_digit(number_without_check: str) -> str:
    c = 0
    for i, ch in enumerate(reversed(number_without_check)):
        c = _D[c][_P[(i + 1) % 8][int(ch)]]
    return str(_INV[c])


AADHAAR_FULL = re.compile(r"^[2-9][0-9]{11}$")
AADHAAR_MASKED = re.compile(r"^X{8}[0-9]{4}$")


def validate_aadhaar(value: str) -> Validation:
    """Accepts the normalised full number (12 digits) or masked form (XXXXXXXX + 4 digits)."""
    if AADHAAR_MASKED.match(value):
        return Validation(VALID, "MASKED_AADHAAR")  # only the visible digits exist; nothing to checksum
    if not AADHAAR_FULL.match(value):
        return Validation(INVALID_FORMAT, "AADHAAR_PATTERN")
    if not verhoeff_valid(value):
        return Validation(CHECKSUM_FAILED, "AADHAAR_VERHOEFF")
    return Validation(VALID, "AADHAAR_VERHOEFF_OK")


# PAN
PAN = re.compile(r"^[A-Z]{5}[0-9]{4}[A-Z]$")
PAN_HOLDER_TYPES = set("PCHFATBLJG")


def validate_pan(value: str) -> Validation:
    if not PAN.match(value):
        return Validation(INVALID_FORMAT, "PAN_PATTERN")
    if value[3] not in PAN_HOLDER_TYPES:
        return Validation(INVALID_FORMAT, "PAN_HOLDER_TYPE")
    return Validation(VALID, "PAN_FORMAT_OK")


# passport + MRZ (ICAO 9303 TD3)
PASSPORT_NO = re.compile(r"^[A-Z][0-9]{7}$")


def validate_passport_number(value: str) -> Validation:
    return Validation(VALID, "PASSPORT_FORMAT_OK") if PASSPORT_NO.match(value) else Validation(INVALID_FORMAT, "PASSPORT_PATTERN")


def mrz_char_value(ch: str) -> int:
    if ch.isdigit():
        return int(ch)
    if "A" <= ch <= "Z":
        return ord(ch) - 55
    return 0  # '<'


def mrz_check_digit(field: str) -> str:
    weights = (7, 3, 1)
    return str(sum(mrz_char_value(c) * weights[i % 3] for i, c in enumerate(field)) % 10)


@dataclass(frozen=True)
class MrzTd3:
    document_code: str
    issuing_state: str
    surname: str
    given_names: str
    document_number: str
    nationality: str
    birth_date: Optional[str]  # ISO
    sex: str
    expiry_date: Optional[str]  # ISO
    checks: dict[str, bool]

    @property
    def all_checks_valid(self) -> bool:
        return all(self.checks.values())


def _mrz_date(yymmdd: str, *, future: bool) -> Optional[str]:
    if not re.fullmatch(r"[0-9]{6}", yymmdd):
        return None
    yy, mm, dd = int(yymmdd[:2]), int(yymmdd[2:4]), int(yymmdd[4:])
    this = date.today().year % 100
    century = 2000 if (yy <= this + (20 if future else 0)) else 1900
    try:
        return date(century + yy, mm, dd).isoformat()
    except ValueError:
        return None


def parse_td3(line1: str, line2: str) -> Optional[MrzTd3]:
    if len(line1) != 44 or len(line2) != 44 or not line1.startswith("P"):
        return None
    names = line1[5:].split("<<", 1)
    surname = names[0].replace("<", " ").strip()
    given = names[1].replace("<", " ").strip() if len(names) > 1 else ""
    number, nationality = line2[0:9], line2[10:13]
    dob, sex, expiry, optional = line2[13:19], line2[20], line2[21:27], line2[28:42]
    composite_src = line2[0:10] + line2[13:20] + line2[21:43]
    checks = {
        "documentNumber": mrz_check_digit(number) == line2[9],
        "birthDate": mrz_check_digit(dob) == line2[19],
        "expiryDate": mrz_check_digit(expiry) == line2[27],
        "optionalData": (mrz_check_digit(optional) == line2[42]) or (set(optional) == {"<"} and line2[42] in "<0"),
        "composite": mrz_check_digit(composite_src) == line2[43],
    }
    return MrzTd3(
        document_code=line1[0:2].replace("<", ""), issuing_state=line1[2:5], surname=surname, given_names=given,
        document_number=number.replace("<", ""), nationality=nationality, birth_date=_mrz_date(dob, future=False),
        sex=sex.replace("<", "X"), expiry_date=_mrz_date(expiry, future=True), checks=checks,
    )


# driving licence
DL_STATE_CODES = {
    "AN", "AP", "AR", "AS", "BR", "CG", "CH", "DD", "DL", "DN", "GA", "GJ", "HP", "HR", "JH", "JK", "KA", "KL", "LA",
    "LD", "MH", "ML", "MN", "MP", "MZ", "NL", "OD", "OR", "PB", "PY", "RJ", "SK", "TN", "TR", "TS", "UK", "UA", "UP", "WB",
}
DL_CURRENT = re.compile(r"^([A-Z]{2})([0-9]{2})([0-9]{4})([0-9]{7})$")


def validate_driving_licence(value: str) -> Validation:
    m = DL_CURRENT.match(value)
    if not m:
        # Older state formats exist; a plausible alphanumeric number is uncertain rather than invalid.
        if re.fullmatch(r"[A-Z]{2}[A-Z0-9]{6,16}", value):
            return Validation(UNCERTAIN, "DL_LEGACY_OR_UNKNOWN_FORMAT")
        return Validation(INVALID_FORMAT, "DL_PATTERN")
    if m.group(1) not in DL_STATE_CODES:
        return Validation(UNCERTAIN, "DL_UNKNOWN_STATE_CODE")
    year = int(m.group(3))
    if not 1950 <= year <= date.today().year:
        return Validation(UNCERTAIN, "DL_IMPLAUSIBLE_YEAR")
    return Validation(VALID, "DL_FORMAT_OK")


# voter ID (EPIC)
EPIC = re.compile(r"^[A-Z]{3}[0-9]{7}$")


def validate_epic(value: str) -> Validation:
    if EPIC.match(value):
        return Validation(VALID, "EPIC_FORMAT_OK")
    if re.fullmatch(r"[A-Z]{2,3}/?[0-9/]{6,20}", value):
        return Validation(UNCERTAIN, "EPIC_LEGACY_FORMAT")
    return Validation(INVALID_FORMAT, "EPIC_PATTERN")


# generic
def validate_birth_date(value: str) -> Validation:
    try:
        d = date.fromisoformat(value)
    except ValueError:
        return Validation(INVALID_FORMAT, "DATE_UNPARSEABLE")
    today = date.today()
    if d > today:
        return Validation(INVALID_FORMAT, "DATE_IN_FUTURE")
    if today.year - d.year > 120:
        return Validation(INVALID_FORMAT, "DATE_IMPLAUSIBLE")
    return Validation(VALID)


def validate_year_of_birth(value: str) -> Validation:
    if not re.fullmatch(r"[0-9]{4}", value):
        return Validation(INVALID_FORMAT, "YEAR_PATTERN")
    y = int(value)
    return Validation(VALID) if date.today().year - 120 <= y <= date.today().year else Validation(INVALID_FORMAT, "YEAR_IMPLAUSIBLE")


def validate_date(value: str) -> Validation:
    try:
        date.fromisoformat(value)
        return Validation(VALID)
    except ValueError:
        return Validation(INVALID_FORMAT, "DATE_UNPARSEABLE")


def validate_expiry_date(value: str) -> Validation:
    try:
        d = date.fromisoformat(value)
    except ValueError:
        return Validation(INVALID_FORMAT, "DATE_UNPARSEABLE")
    return Validation(VALID) if d >= date.today() else Validation(UNCERTAIN, "DOCUMENT_EXPIRED")


def validate_licence_validity(value: str) -> Validation:
    """Driving licence validity date: a real calendar date only. Whether it has passed is not judged here: the
    catalogue's expiry rule compares it with today in the configured time zone (see document_validation.expiry)."""
    try:
        d = date.fromisoformat(value)
    except ValueError:
        return Validation(UNCERTAIN, "EXPIRY_DATE_INVALID")
    return Validation(VALID) if 1950 <= d.year < 2100 else Validation(UNCERTAIN, "EXPIRY_DATE_INVALID")


def validate_name(value: str) -> Validation:
    if re.fullmatch(r"[A-Z][A-Z .'-]{1,79}", value.upper()) and any(c.isalpha() for c in value):
        return Validation(VALID)
    return Validation(UNCERTAIN, "NAME_UNUSUAL_CHARACTERS")


def validate_present(value: str) -> Validation:
    return Validation(VALID) if value.strip() else Validation(MISSING)


VALIDATORS: dict[str, Callable[[str], Validation]] = {
    "aadhaar": validate_aadhaar,
    "pan": validate_pan,
    "passport_number": validate_passport_number,
    "driving_licence": validate_driving_licence,
    "epic": validate_epic,
    "birth_date": validate_birth_date,
    "year_of_birth": validate_year_of_birth,
    "date": validate_date,
    "expiry_date": validate_expiry_date,
    "licence_validity": validate_licence_validity,
    "name": validate_name,
    "present": validate_present,
}
