"""Document expiry: strict reading of an Indian validity date and the date-only comparison (approved rule R1).

Only documents whose catalogue entry has an ``expiry`` rule use this (currently the driving licence). Rules:

* The validity convention is VALID_THROUGH_EXPIRY_DATE: a document is valid up to and including its expiry date.
* "Today" is the calendar date in the configured time zone (``EKYC_DOCUMENT_TIMEZONE``, default Asia/Kolkata). Only
  dates are compared; times never matter.
* An expiry date is **established** only when it was read unambiguously, with HIGH confidence, from a confidently
  classified document without glare. Only an established past date makes a document EXPIRED. Anything less is
  UNRESOLVED and needs recapture or manual review: an OCR problem is never reported as expiry.

Nothing here logs or returns the date itself except as the field value the caller already holds.
"""
from __future__ import annotations

import re
from dataclasses import dataclass
from datetime import date, datetime, timezone
from typing import Callable, Optional
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError

from modules.field_extraction.text import TO_DIGIT

# Expiry status values shared with the .NET contract.
VALID = "VALID"
EXPIRED = "EXPIRED"
UNRESOLVED = "UNRESOLVED"

RULE = "VALID_THROUGH_EXPIRY_DATE"
DEFAULT_TIME_ZONE = "Asia/Kolkata"

# Codes (machine-readable, never contain the date).
EXPIRY_VALID = "EXPIRY_VALID"
EXPIRES_TODAY = "EXPIRES_TODAY"
DOCUMENT_EXPIRED = "DOCUMENT_EXPIRED"
EXPIRY_NOT_READ = "EXPIRY_NOT_READ"                # missing or unreadable -> recapture
EXPIRY_LOW_CONFIDENCE = "EXPIRY_LOW_CONFIDENCE"    # read, but too unreliable -> recapture
EXPIRY_DATE_INVALID = "EXPIRY_DATE_INVALID"        # date-like text that is not a real date -> manual review
EXPIRY_DATE_AMBIGUOUS = "EXPIRY_DATE_AMBIGUOUS"    # several dates, 2-digit year or repaired characters -> review
EXPIRY_UNCERTAIN = "EXPIRY_UNCERTAIN"              # a date was read but cannot be relied on -> manual review

# dd/mm/yyyy, dd-mm-yyyy, dd.mm.yyyy (Indian day-first convention), allowing common OCR letter/digit confusions.
_FULL = re.compile(r"(?<![0-9A-Z])([0-3OIlSB]?[0-9OIlDSB])\s?[/\-.]\s?([01OIl]?[0-9OIlSB])\s?[/\-.]\s?([0-9OIlSB]{4})(?![0-9])")
# dd/mm/yy: a two-digit year is never guessed.
_SHORT = re.compile(r"(?<![0-9])([0-3]?[0-9])\s?[/\-.]\s?([01]?[0-9])\s?[/\-.]\s?([0-9]{2})(?![0-9])")
_PLAUSIBLE_YEARS = range(1950, 2100)


@dataclass(frozen=True)
class DateReading:
    """Outcome of reading the text next to a validity label."""
    iso: Optional[str]          # the date as yyyy-mm-dd when exactly one real date was read
    display: Optional[str]      # what to show when no single real date exists (the normalised text read)
    status: str                 # VALID | UNCERTAIN | MISSING (validation status for the field)
    code: Optional[str]


@dataclass(frozen=True)
class ExpiryDecision:
    status: str                 # VALID | EXPIRED | UNRESOLVED
    code: str
    evaluated_on: str           # ISO date "today" in the time zone
    time_zone: str
    rule: str = RULE


def read_validity_date(text: str) -> DateReading:
    """Reads the validity date from the value text next to its label (strict; never guesses)."""
    upper = text.upper()
    dates: list[str] = []
    invalid: list[str] = []
    repaired = False
    for m in _FULL.finditer(upper):
        raw = m.groups()
        digits = tuple(g.translate(TO_DIGIT) for g in raw)
        if not all(d.isdigit() for d in digits):
            continue
        repaired = repaired or digits != raw
        d, mo, y = (int(x) for x in digits)
        try:
            if y not in _PLAUSIBLE_YEARS:
                raise ValueError("implausible year")
            iso = date(y, mo, d).isoformat()
        except ValueError:
            invalid.append(f"{digits[0].zfill(2)}-{digits[1].zfill(2)}-{digits[2]}")
            continue
        if iso not in dates:
            dates.append(iso)
    if len(dates) > 1:
        return DateReading(min(dates), None, "UNCERTAIN", EXPIRY_DATE_AMBIGUOUS)  # e.g. separate NT and TR validity
    if len(dates) == 1:
        if invalid or repaired:
            return DateReading(dates[0], None, "UNCERTAIN", EXPIRY_DATE_AMBIGUOUS)
        return DateReading(dates[0], None, "VALID", None)
    if invalid:
        return DateReading(None, invalid[0], "UNCERTAIN", EXPIRY_DATE_INVALID)
    short = _SHORT.search(upper)
    if short:
        return DateReading(None, "-".join(g.zfill(2) for g in short.groups()), "UNCERTAIN", EXPIRY_DATE_AMBIGUOUS)
    return DateReading(None, None, "MISSING", EXPIRY_NOT_READ)


def _utc_now() -> datetime:
    return datetime.now(timezone.utc)


# Replaceable clock (tests).
now: Callable[[], datetime] = _utc_now


def today_in(time_zone: str) -> date:
    try:
        tz = ZoneInfo(time_zone)
    except (ZoneInfoNotFoundError, ValueError) as exc:
        raise ValueError(f"Unknown time zone '{time_zone}' (EKYC_DOCUMENT_TIMEZONE)") from exc
    return now().astimezone(tz).date()


def decide(*, iso: Optional[str], field_status: str, field_code: Optional[str], band: str, established_context: bool,
           today: date, time_zone: str) -> ExpiryDecision:
    """Expiry decision for one document.

    ``established_context`` is False when something about the document makes any reading unreliable (uncertain or
    mismatched classification, glare). ``band`` is the field's confidence band.
    """
    on = today.isoformat()
    if field_status == "MISSING" or iso is None and field_code in (None, EXPIRY_NOT_READ):
        return ExpiryDecision(UNRESOLVED, EXPIRY_NOT_READ, on, time_zone)
    if iso is None:  # invalid or ambiguous text, no usable date
        return ExpiryDecision(UNRESOLVED, field_code or EXPIRY_UNCERTAIN, on, time_zone)
    if band == "LOW":
        return ExpiryDecision(UNRESOLVED, EXPIRY_LOW_CONFIDENCE, on, time_zone)
    if field_status != "VALID":
        return ExpiryDecision(UNRESOLVED, field_code or EXPIRY_UNCERTAIN, on, time_zone)
    expiry = date.fromisoformat(iso)
    reliable = band == "HIGH" and established_context
    if expiry < today:
        return ExpiryDecision(EXPIRED if reliable else UNRESOLVED, DOCUMENT_EXPIRED if reliable else EXPIRY_UNCERTAIN, on, time_zone)
    if not reliable:
        return ExpiryDecision(UNRESOLVED, EXPIRY_UNCERTAIN, on, time_zone)
    return ExpiryDecision(VALID, EXPIRES_TODAY if expiry == today else EXPIRY_VALID, on, time_zone)
