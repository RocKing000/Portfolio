"""VIZ-to-MRZ comparison.  Pure functions on already-extracted strings.

Agreement between the printed (VIZ) field and the machine-readable zone is a consistency signal only.  It is not evidence that
the passport is genuine or unaltered (both zones are printed by the same personalisation process and can be altered together).

A comparison is never "fixed" by guessing: where the sources do not document a mapping the status is UNRESOLVED_MAPPING.
"""
from __future__ import annotations

import re
import unicodedata
from dataclasses import dataclass
from typing import Optional

from .mrz import VALID, MrzResult

AGREE, DISAGREE = "AGREE", "DISAGREE"
VIZ_MISSING, MRZ_UNAVAILABLE, MRZ_UNRELIABLE = "VIZ_MISSING", "MRZ_UNAVAILABLE", "MRZ_UNRELIABLE"
UNRESOLVED_MAPPING, AGREE_PREFIX = "UNRESOLVED_MAPPING", "AGREE_MRZ_MAY_BE_TRUNCATED"


@dataclass(frozen=True)
class Comparison:
    field: str
    status: str

    @property
    def agrees(self) -> bool:
        return self.status in (AGREE, AGREE_PREFIX)


def normalise_name_for_mrz(viz: str) -> str:
    """Apply the ICAO Doc 9303-3 name conventions to a printed name so it can be compared with the MRZ form:
    Latin diacritics transliterated, apostrophe omitted (components combined), hyphen -> separator, case folded, spaces collapsed."""
    s = unicodedata.normalize("NFKD", viz)
    s = "".join(c for c in s if not unicodedata.combining(c))
    s = s.upper().replace("'", "").replace("\u2019", "").replace("-", " ").replace(",", " ").replace(".", " ")
    return re.sub(r"\s+", " ", s).strip()


_VIZ_DATE = re.compile(r"^(\d{2})[/\-. ](\d{2})[/\-. ](\d{4})$")


def _viz_date(value: str):
    m = _VIZ_DATE.match(value.strip())
    return (int(m.group(1)), int(m.group(2)), int(m.group(3))) if m else None


def compare(viz: dict[str, Optional[str]], mrz: MrzResult) -> dict[str, Comparison]:
    """viz keys: passportNumber, surname, givenNames, dateOfBirth, dateOfExpiry, sex, nationality (strings as extracted)."""
    out: dict[str, Comparison] = {}

    def gate(field: str, check: Optional[str]) -> Optional[Comparison]:
        if not mrz.parsed:
            return Comparison(field, MRZ_UNAVAILABLE)
        if check is not None and not mrz.field_trusted(check):
            return Comparison(field, MRZ_UNRELIABLE)
        if not viz.get(field):
            return Comparison(field, VIZ_MISSING)
        return None

    # passport number: exact, no character-confusion equivalence
    g = gate("passportNumber", "documentNumber")
    out["passportNumber"] = g or Comparison("passportNumber", AGREE if viz["passportNumber"].strip().upper() == mrz.document_number else DISAGREE)

    # dates: compare YY, MM, DD only, so no century is ever guessed
    for fld, d, check in (("dateOfBirth", mrz.birth, "birthDate"), ("dateOfExpiry", mrz.expiry, "expiryDate")):
        g = gate(fld, check)
        if g:
            out[fld] = g
            continue
        parsed = _viz_date(viz[fld])
        if parsed is None or d is None or d.yy is None:
            out[fld] = Comparison(fld, UNRESOLVED_MAPPING)
        else:
            dd, mm, yyyy = parsed
            out[fld] = Comparison(fld, AGREE if (yyyy % 100, mm, dd) == (d.yy, d.month, d.day) else DISAGREE)

    # names: no check digit protects them, so only the parse is required
    for fld in ("surname", "givenNames"):
        g = gate(fld, None)
        if g:
            out[fld] = g
            continue
        mrz_part = mrz.name.surname if fld == "surname" else mrz.name.given_names
        v = normalise_name_for_mrz(viz[fld])
        if v == mrz_part:
            out[fld] = Comparison(fld, AGREE)
        elif mrz.name.maybe_truncated and v.startswith(mrz_part) and mrz_part:
            out[fld] = Comparison(fld, AGREE_PREFIX)
        else:
            out[fld] = Comparison(fld, DISAGREE)

    # sex: ICAO MRZ allows F, M or '<'.  The 2017 MEA field table lists M/F/T for the VIZ; the sources do not say what the MRZ
    # carries for T, so any value other than M/F is an unresolved mapping and goes to a human.
    g = gate("sex", None)
    if g:
        out["sex"] = g
    else:
        v = viz["sex"].strip().upper()
        if v in ("M", "F") and mrz.sex in ("M", "F"):
            out["sex"] = Comparison("sex", AGREE if v == mrz.sex else DISAGREE)
        else:
            out["sex"] = Comparison("sex", UNRESOLVED_MAPPING)

    # nationality: only INDIAN <-> IND is documented for this project; anything else is unresolved
    g = gate("nationality", None)
    if g:
        out["nationality"] = g
    else:
        v = viz["nationality"].strip().upper()
        out["nationality"] = Comparison("nationality", (AGREE if mrz.nationality == "IND" else DISAGREE) if v in ("INDIAN", "IND") else UNRESOLVED_MAPPING)
    return out
