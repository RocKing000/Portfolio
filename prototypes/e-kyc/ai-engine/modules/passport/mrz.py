"""Strict ICAO Doc 9303 TD3 (passport) MRZ parser.  Separately testable; no OCR, no I/O, no logging.

Normative basis (verified against the Eighth Edition text held locally, see docs/passport/PASSPORT_SOURCE_REGISTER.md):
  * Part 3 s4.8  dates are YYMMDD, unknown parts are filler '<'.
  * Part 3 s4.9  check digit: modulus 10, repeating weights 7,3,1; '<' = 0; A..Z = 10..35.
  * Part 4 s4.2.2 TD3 layout: line 1 = code(2) issuer(3) name(39); line 2 = number(9) cd nationality(3) dob(6) cd sex(1)
                   expiry(6) cd optional(14) cd composite-cd.  Composite covers positions 1-10, 14-20, 22-43.
  * Part 4 s4.2.3 name field is 39 chars; a LAST alphabetic character may indicate truncation.
  * Part 4 line 2 pos 43: when the optional field is all fillers its check digit may be '0' or '<'.
  * Part 3 name rules: apostrophe omitted (components combined), hyphen = one filler.

Design rules enforced here (docs/passport/MRZ_RULES_AND_TEST_CASES.md):
  * The strict parser NEVER corrects a character.  Illegal characters are reported, not repaired.
  * `propose_ocr_repairs` returns a *proposal* with explicit per-position corrections; nothing is applied until the caller
    re-parses the repaired text, and the result then carries `repairs` so downstream policy sends it to review.
  * A valid check digit shows the characters are internally consistent.  It does NOT show the document is genuine or unaltered.
  * Dates are never given a century silently: see `century_candidates`.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from datetime import date
from typing import Optional

LINE_LENGTH = 44
FILLER = "<"
MRZ_CHARSET = re.compile(r"^[A-Z0-9<]*$")

# Check-digit result vocabulary
VALID, INVALID, NOT_APPLICABLE, UNREADABLE = "VALID", "INVALID", "NOT_APPLICABLE", "UNREADABLE"

# Provisional plausibility windows used ONLY to decide whether a two-digit year has one or two possible centuries.
# They are policy parameters, not evidence-derived thresholds (see docs): widening them can only make more dates "ambiguous".
BIRTH_MAX_AGE_YEARS = 120
EXPIRY_PAST_YEARS = 30
EXPIRY_FUTURE_YEARS = 20


def char_value(ch: str) -> Optional[int]:
    """ICAO value of one MRZ character, or None when the character is not allowed in the MRZ."""
    if "0" <= ch <= "9":
        return int(ch)
    if "A" <= ch <= "Z":
        return ord(ch) - 55
    if ch == FILLER:
        return 0
    return None


def check_digit(data: str) -> Optional[str]:
    """Check digit of `data`, or None if it contains a character that is not valid in the MRZ."""
    total = 0
    for i, ch in enumerate(data):
        v = char_value(ch)
        if v is None:
            return None
        total += v * (7, 3, 1)[i % 3]
    return str(total % 10)


def _grade(data: str, digit: str) -> str:
    if not digit.isdigit():
        return INVALID
    expected = check_digit(data)
    if expected is None:
        return UNREADABLE
    return VALID if expected == digit else INVALID


@dataclass(frozen=True)
class MrzDate:
    raw: str                      # six characters as read, e.g. "900814" or "90<<14"
    yy: Optional[int]
    month: Optional[int]
    day: Optional[int]
    valid_calendar: bool          # real month/day (any leap-year day accepted for yy because the century is not yet known)
    partial: bool                 # contains filler characters (unknown part, Part 3 s4.8)
    candidates: tuple[str, ...]   # ISO dates that are plausible for the kind of date; 0, 1 or 2 entries
    ambiguous: bool               # two or more plausible centuries: the MRZ alone does not say which
    iso: Optional[str]            # set ONLY when exactly one candidate exists

    @property
    def resolved(self) -> bool:
        return self.iso is not None


def _add_years(d: date, years: int) -> date:
    try:
        return d.replace(year=d.year + years)
    except ValueError:  # 29 Feb
        return d.replace(year=d.year + years, day=28)


def century_candidates(raw: str, kind: str, today: date) -> MrzDate:
    """Interpret a YYMMDD string.  kind is 'birth' or 'expiry'.  Never picks a century when two are plausible."""
    if len(raw) != 6 or not MRZ_CHARSET.match(raw):
        return MrzDate(raw, None, None, None, False, False, (), False, None)
    partial = FILLER in raw
    if partial or not raw.isdigit():
        return MrzDate(raw, None, None, None, False, partial, (), False, None)
    yy, mm, dd = int(raw[:2]), int(raw[2:4]), int(raw[4:])
    if kind == "birth":
        lo, hi = _add_years(today, -BIRTH_MAX_AGE_YEARS), today
    else:
        lo, hi = _add_years(today, -EXPIRY_PAST_YEARS), _add_years(today, EXPIRY_FUTURE_YEARS)
    cands = []
    calendar_ok = False
    for century in (1900, 2000):
        try:
            d = date(century + yy, mm, dd)
        except ValueError:
            continue
        calendar_ok = True
        if lo <= d <= hi:
            cands.append(d.isoformat())
    # a calendar-valid date with no plausible century is reported valid_calendar=True, candidates=() (implausible)
    return MrzDate(raw, yy, mm, dd, calendar_ok, False, tuple(cands), len(cands) > 1, cands[0] if len(cands) == 1 else None)


@dataclass(frozen=True)
class MrzName:
    surname: str                  # components joined by a single space
    given_names: str
    separator_found: bool         # '<<' followed by at least one given-name character
    maybe_truncated: bool         # last character of the 39-char name field is a letter (Part 4 s4.2.3)
    raw_field: str = field(repr=False)   # in-memory only; never persisted or logged


def parse_name_field(field39: str) -> MrzName:
    maybe_truncated = bool(field39) and field39[-1].isalpha()
    sep = field39.find("<<")
    if sep < 0:
        primary, secondary = field39, ""
    else:
        primary, secondary = field39[:sep], field39[sep + 2:]
    found = bool(secondary.strip(FILLER))      # '<<' followed only by fillers is padding, not a given-name separator
    join = lambda s: " ".join(p for p in s.split(FILLER) if p)  # noqa: E731
    return MrzName(join(primary), join(secondary), found, maybe_truncated, field39)


@dataclass(frozen=True)
class MrzRepair:
    line: int          # 1 or 2
    position: int      # 1-based MRZ character position
    original: str
    proposed: str
    reason: str        # e.g. NUMERIC_POSITION_LETTER


@dataclass
class MrzResult:
    status: str                              # NOT_PRESENT | INVALID_STRUCTURE | PARSED
    issues: list[str] = field(default_factory=list)
    repairs: list[MrzRepair] = field(default_factory=list)   # non-empty only when the text came from propose_ocr_repairs
    document_code: str = ""
    issuing_state: str = ""
    name: Optional[MrzName] = None
    document_number: str = ""                # fillers removed; NOT trusted unless checks['documentNumber'] == VALID
    nationality: str = ""
    birth: Optional[MrzDate] = None
    sex: str = ""                            # 'M', 'F' or '<' (unspecified) exactly as printed
    expiry: Optional[MrzDate] = None
    optional_data_present: bool = False      # presence only: the content is not exposed or stored
    checks: dict[str, str] = field(default_factory=dict)

    @property
    def parsed(self) -> bool:
        return self.status == "PARSED"

    @property
    def all_checks_valid(self) -> bool:
        return self.parsed and bool(self.checks) and all(v == VALID for v in self.checks.values())

    def field_trusted(self, name: str) -> bool:
        """A MRZ field's characters are internally consistent (NOT 'genuine'): its own check digit is VALID and the line parsed."""
        return self.parsed and self.checks.get(name) == VALID


def parse_td3(line1: str, line2: str, today: Optional[date] = None) -> MrzResult:
    """Strictly parse two 44-character lines.  Never repairs.  `today` is injectable for deterministic tests."""
    today = today or date.today()
    if not line1 and not line2:
        return MrzResult("NOT_PRESENT", ["MRZ_NOT_PRESENT"])
    res = MrzResult("INVALID_STRUCTURE")
    if len(line1) != LINE_LENGTH:
        res.issues.append("LINE1_LENGTH")
    if len(line2) != LINE_LENGTH:
        res.issues.append("LINE2_LENGTH")
    for n, ln in ((1, line1), (2, line2)):
        if not MRZ_CHARSET.match(ln):
            res.issues.append(f"LINE{n}_ILLEGAL_CHARACTER")
    if res.issues:
        return res
    if line1[0] != "P":
        res.issues.append("DOCUMENT_CODE_NOT_PASSPORT")   # Part 4: first character shall be P
        return res

    res.status = "PARSED"
    res.document_code = line1[:2].replace(FILLER, "")
    res.issuing_state = line1[2:5]
    res.name = parse_name_field(line1[5:])
    if not res.name.separator_found:
        res.issues.append("GIVEN_NAMES_EMPTY")
    if not res.name.surname:
        res.issues.append("SURNAME_EMPTY")

    number, nat = line2[0:9], line2[10:13]
    dob, sex, exp, opt = line2[13:19], line2[20], line2[21:27], line2[28:42]
    res.document_number = number.replace(FILLER, "")
    res.nationality = nat
    res.sex = sex
    if sex not in ("M", "F", FILLER):
        res.issues.append("SEX_NOT_M_F_OR_FILLER")        # Part 4: F, M or '<' only
    res.optional_data_present = set(opt) != {FILLER}
    res.birth = century_candidates(dob, "birth", today)
    res.expiry = century_candidates(exp, "expiry", today)

    opt_digit = line2[42]
    if set(opt) == {FILLER}:
        opt_grade = VALID if opt_digit in ("0", FILLER) else INVALID   # Part 4 pos 43: '0' or '<' when the field is unused
    else:
        opt_grade = _grade(opt, opt_digit)
    composite_src = line2[0:10] + line2[13:20] + line2[21:43]
    res.checks = {
        "documentNumber": _grade(number, line2[9]),
        "birthDate": _grade(dob, line2[19]),
        "expiryDate": _grade(exp, line2[27]),
        "optionalData": opt_grade,
        "composite": _grade(composite_src, line2[43]),
    }
    for name, grade in res.checks.items():
        if grade != VALID:
            res.issues.append(f"CHECK_{name.upper()}_{grade}")
    if not res.birth.valid_calendar:
        res.issues.append("BIRTH_DATE_NOT_A_DATE")
    if not res.expiry.valid_calendar:
        res.issues.append("EXPIRY_DATE_NOT_A_DATE")
    return res


# repair proposals
_LETTER_TO_DIGIT = {"O": "0", "Q": "0", "D": "0", "I": "1", "L": "1", "Z": "2", "S": "5", "G": "6", "B": "8"}
_DIGIT_TO_LETTER = {"0": "O", "1": "I", "2": "Z", "5": "S", "6": "G", "8": "B"}
# 1-based positions that must be digits / must be letters on line 2 / line 1 (Part 4 s4.2.2)
_L2_DIGITS = (10, 14, 15, 16, 17, 18, 19, 20, 22, 23, 24, 25, 26, 27, 28, 43, 44)
_L2_LETTERS = (11, 12, 13)
_L1_LETTERS = tuple(range(3, 6))   # issuing state


def propose_ocr_repairs(line1: str, line2: str) -> tuple[str, str, list[MrzRepair]]:
    """Return (line1', line2', repairs).  Position-class repairs only; the passport-number field and the optional field are
    never touched because either letters or digits are legal there.  The caller must re-run `parse_td3` on the result and the
    result must be treated as a REPAIRED reading (see decision.py): a repair that happens to satisfy a check digit is still a guess."""
    repairs: list[MrzRepair] = []
    l1, l2 = list(line1), list(line2)
    if len(line1) == LINE_LENGTH:
        for p in _L1_LETTERS:
            ch = l1[p - 1]
            if ch in _DIGIT_TO_LETTER:
                repairs.append(MrzRepair(1, p, ch, _DIGIT_TO_LETTER[ch], "ALPHA_POSITION_DIGIT"))
                l1[p - 1] = _DIGIT_TO_LETTER[ch]
    if len(line2) == LINE_LENGTH:
        for p in _L2_DIGITS:
            ch = l2[p - 1]
            if ch in _LETTER_TO_DIGIT:
                repairs.append(MrzRepair(2, p, ch, _LETTER_TO_DIGIT[ch], "NUMERIC_POSITION_LETTER"))
                l2[p - 1] = _LETTER_TO_DIGIT[ch]
        for p in _L2_LETTERS:
            ch = l2[p - 1]
            if ch in _DIGIT_TO_LETTER:
                repairs.append(MrzRepair(2, p, ch, _DIGIT_TO_LETTER[ch], "ALPHA_POSITION_DIGIT"))
                l2[p - 1] = _DIGIT_TO_LETTER[ch]
    return "".join(l1), "".join(l2), repairs


def parse_with_repairs(line1: str, line2: str, today: Optional[date] = None) -> MrzResult:
    """Parse after explicit position-class repairs.  The returned result always lists the repairs applied."""
    r1, r2, repairs = propose_ocr_repairs(line1, line2)
    res = parse_td3(r1, r2, today)
    res.repairs = repairs
    return res


def candidate_lines(text_lines: list[str]) -> Optional[tuple[str, str]]:
    """Pick two consecutive MRZ-looking lines from OCR text lines WITHOUT altering characters (whitespace removal only).
    Returns None when no pair of lines with the right alphabet and a plausible length exists."""
    cleaned = [re.sub(r"\s+", "", ln.upper()) for ln in text_lines]
    looks = [c for c in cleaned if len(c) >= 30 and c.count(FILLER) >= 2 and MRZ_CHARSET.match(c)]
    for a, b in zip(looks, looks[1:]):
        if a.startswith("P"):
            return a, b
    return None
