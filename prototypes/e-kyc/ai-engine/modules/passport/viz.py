"""Independent VIZ (visual inspection zone) extraction for a passport data page.  Evaluation-only: not wired into the live OCR route.

Why this module exists (Phase 4.3).  The Phase 2 extractor (`modules/field_extraction/extractors.py::extract_passport`) fills a field
from the MRZ whenever the printed value could not be read (`ex.put(name, Candidate(mv, ..., "mrz"))`).  The merged value then looks like
a printed value, so a later VIZ/MRZ comparison compares the MRZ with itself and reports agreement.  Here the VIZ is read WITHOUT ever
seeing the MRZ:

  * MRZ-looking lines are removed from the input before any VIZ field is located; the MRZ is not a parameter of this module.
  * A field that cannot be read is reported MISSING / UNREADABLE.  It is never filled from anywhere else.
  * No character is silently corrected.  A value that would only fit its expected shape after a character-class substitution
    (O/0, I/1 ...) is reported AMBIGUOUS with the substitution kept as a separate, unapplied PROPOSAL.
  * OCR confidence is the raw engine score of the line the value came from.  It is kept next to, never merged with, the status.

Value location.  Printed values are found through the catalogue's field labels.  Where the value sits relative to its label is a
property of a layout.  No Indian passport layout is established in this project (see docs/passport/PASSPORT_LAYOUT_MATRIX.md), so the
only relations offered are for the project-drawn SPECIMEN mock pages (`SYNTHETIC_*`) plus the generic label-anchored rule the existing
extractor uses (same line, else the line below).  A caller must name a synthetic relation explicitly; nothing is detected or guessed.

Raw values are held in memory only (excluded from `repr`); `VizResult.public()` carries statuses and confidences, never values.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from datetime import date
from typing import Iterable, Mapping, Optional, Sequence

from modules.field_extraction.text import TO_ALPHA, TO_DIGIT, Lines, fix_by_shape
from modules.ocr.engines import OcrLine

# extraction status vocabulary (separate from the reconciliation outcome vocabulary)
READ, MISSING, UNREADABLE, AMBIGUOUS, INVALID = "READ", "MISSING", "UNREADABLE", "AMBIGUOUS", "INVALID"
STATUSES = (READ, MISSING, UNREADABLE, AMBIGUOUS, INVALID)

# where a value sits relative to its label.  GENERIC is the existing rule; the SYNTHETIC_* relations describe ONLY the three
# project-drawn mock templates in modules/passport/datasets/images.py.  They are not an Indian passport layout.
GENERIC = "GENERIC_LABEL_ANCHORED"
SYNTHETIC_VALUE_RIGHT = "SYNTHETIC_VALUE_RIGHT_OF_LABEL"
SYNTHETIC_VALUE_BELOW = "SYNTHETIC_VALUE_BELOW_LABEL"
SYNTHETIC_VALUE_LEFT = "SYNTHETIC_VALUE_LEFT_OF_LABEL"
RELATIONS = (GENERIC, SYNTHETIC_VALUE_RIGHT, SYNTHETIC_VALUE_BELOW, SYNTHETIC_VALUE_LEFT)
# Same-row tolerance, as a fraction of the label's height.  A parameter of the SYNTHETIC mock pages only (documented, not tuned).
SAME_ROW_FRACTION = 0.5

VIZ_FIELDS = ("passportNumber", "surname", "givenNames", "nationality", "sex", "dateOfBirth", "placeOfBirth", "dateOfIssue", "placeOfIssue", "dateOfExpiry")
DATE_FIELDS = ("dateOfBirth", "dateOfIssue", "dateOfExpiry")
NAME_FIELDS = ("surname", "givenNames")
PLACE_FIELDS = ("placeOfBirth", "placeOfIssue")

# Project rule (NOT evidence; only the 8-character length is evidenced by the MEA 2017 table): one letter then seven digits.
NUMBER_SHAPE = "A9999999"
_NUMBER_RE = re.compile(r"^[A-Z][0-9]{7}$")
_NUMBER_CHARS = re.compile(r"^[A-Z0-9]{1,15}$")

_CONFUSABLE_DIGIT_CHARS = "".join(sorted(chr(c) for c in TO_DIGIT if chr(c).isupper()))   # upper-case letters the shared table maps to digits


def default_aliases() -> dict[str, tuple[str, ...]]:
    """Label aliases from the passport entry of the document catalogue (the same source the Phase 2 extractor uses)."""
    from modules.catalogue import load_catalogue
    spec = load_catalogue().documents["PASSPORT"]
    return {f: spec.field(f).aliases for f in VIZ_FIELDS}


# result models
@dataclass(frozen=True)
class VizField:
    name: str
    status: str
    code: Optional[str] = None                                  # why: LABEL_NOT_FOUND, VALUE_NOT_FOUND, CHARACTERS_NOT_ALLOWED, ...
    value: Optional[str] = field(default=None, repr=False)      # in memory only.  READ: the value; AMBIGUOUS / INVALID: the value as read
    proposed: Optional[str] = field(default=None, repr=False)   # an UNAPPLIED substitution proposal (AMBIGUOUS only)
    confidence: Optional[float] = None                          # raw OCR engine score of the source line; NOT a probability
    location: Optional[str] = None                              # SAME_LINE | RELATION name; how the value was associated with its label
    shape_conforms: Optional[bool] = None                       # passport number only: project shape rule satisfied as read

    @property
    def has_value(self) -> bool:
        return self.status in (READ, AMBIGUOUS, INVALID) and self.value is not None

    def public(self) -> dict:
        return {"field": self.name, "status": self.status, "code": self.code, "confidence": self.confidence, "location": self.location,
                "shapeConforms": self.shape_conforms, "proposalPresent": self.proposed is not None}


@dataclass(frozen=True)
class VizResult:
    fields: dict[str, VizField]
    relation: str
    mrz_lines_excluded: int          # how many MRZ-looking lines were set aside before reading (they are never VIZ values)

    def get(self, name: str) -> VizField:
        return self.fields[name]

    def public(self) -> dict:
        return {"relation": self.relation, "mrzLinesExcluded": self.mrz_lines_excluded, "fields": {k: v.public() for k, v in self.fields.items()}}


# MRZ line filter
def looks_like_mrz(text: str) -> bool:
    """Same alphabet/filler/length test the Phase 4.1 `candidate_lines` uses; characters are not altered."""
    c = re.sub(r"\s+", "", text.upper())
    return len(c) >= 30 and c.count("<") >= 2 and re.fullmatch(r"[A-Z0-9<]+", c) is not None


# interpretation
def _norm_text(t: str) -> str:
    return re.sub(r"\s+", " ", t).strip()


def _read_number(text: str) -> tuple[str, Optional[str], Optional[str], Optional[str], Optional[bool]]:
    """-> (status, code, value, proposed, shape_conforms).  Whitespace inside the number is removed (formatting, not a character change)."""
    raw = re.sub(r"\s+", "", text).upper()
    if not raw:
        return MISSING, "VALUE_EMPTY", None, None, None
    if not _NUMBER_CHARS.match(raw):
        return UNREADABLE, "CHARACTERS_NOT_ALLOWED", None, None, None
    if _NUMBER_RE.match(raw):
        return READ, None, raw, None, True
    fixed = fix_by_shape(raw, NUMBER_SHAPE)
    if fixed is not None and fixed != raw:
        return AMBIGUOUS, "SHAPE_ONLY_AFTER_CHARACTER_SUBSTITUTION", raw, fixed, False
    return READ, "SHAPE_NOT_PROJECT_RULE", raw, None, False   # readable text that is not the project shape: compared as read, never repaired


def _read_date(text: str) -> tuple[str, Optional[str], Optional[str], Optional[str]]:
    t = re.sub(r"\s*([/\-.])\s*", r"\1", _norm_text(text).upper())
    if not t:
        return MISSING, "VALUE_EMPTY", None, None
    m = re.fullmatch(r"(\d{2})[/\-.](\d{2})[/\-.](\d{4})", t)
    if m:
        dd, mm, yyyy = m.groups()
        try:
            date(int(yyyy), int(mm), int(dd))
        except ValueError:
            return INVALID, "NOT_A_CALENDAR_DATE", f"{dd}/{mm}/{yyyy}", None
        return READ, None, f"{dd}/{mm}/{yyyy}", None
    cls = f"[0-9{_CONFUSABLE_DIGIT_CHARS}]"
    m = re.fullmatch(rf"({cls}{{2}})[/\-.]({cls}{{2}})[/\-.]({cls}{{4}})", t)
    if m:
        raw = "/".join(m.groups())
        fixed = raw.translate(TO_DIGIT)
        if re.fullmatch(r"\d{2}/\d{2}/\d{4}", fixed):
            return AMBIGUOUS, "DIGITS_ONLY_AFTER_CHARACTER_SUBSTITUTION", raw, fixed
    return UNREADABLE, "NOT_A_DATE_FORMAT", None, None


def _read_name(text: str) -> tuple[str, Optional[str], Optional[str], Optional[str]]:
    t = _norm_text(text).upper()
    if not t:
        return MISSING, "VALUE_EMPTY", None, None
    if re.fullmatch(r"[A-Z][A-Z .'\-]*", t):
        return (READ, None, t, None) if len(re.sub(r"[^A-Z]", "", t)) >= 2 else (UNREADABLE, "TOO_SHORT", None, None)
    if re.fullmatch(r"[A-Z0-9][A-Z0-9 .'\-]*", t) and re.search(r"[0-9]", t) and re.search(r"[A-Z]", t):
        fixed = t.translate(str.maketrans({k: v for k, v in TO_ALPHA.items() if chr(k).isdigit()}))
        if re.fullmatch(r"[A-Z][A-Z .'\-]*", fixed):
            return AMBIGUOUS, "LETTERS_ONLY_AFTER_CHARACTER_SUBSTITUTION", t, fixed
    return UNREADABLE, "CHARACTERS_NOT_ALLOWED", None, None


def _read_sex(text: str) -> tuple[str, Optional[str], Optional[str], Optional[str]]:
    t = _norm_text(text).upper()
    if not t:
        return MISSING, "VALUE_EMPTY", None, None
    # any single letter is kept as read: deciding which letters are meaningful is the comparison's job (an undocumented one is UNRESOLVED_MAPPING)
    return (READ, None, t, None) if re.fullmatch(r"[A-Z]", t) else (UNREADABLE, "NOT_A_SINGLE_LETTER", None, None)


def _read_text(text: str, min_letters: int) -> tuple[str, Optional[str], Optional[str], Optional[str]]:
    t = _norm_text(text).upper().strip(" :,.")
    if not t:
        return MISSING, "VALUE_EMPTY", None, None
    if re.search(r"[0-9]", t) or not re.fullmatch(r"[A-Z .,'\-/]+", t):
        return UNREADABLE, "CHARACTERS_NOT_ALLOWED", None, None
    return (READ, None, t, None) if len(re.sub(r"[^A-Z]", "", t)) >= min_letters else (UNREADABLE, "TOO_SHORT", None, None)


def interpret(name: str, text: str) -> tuple[str, Optional[str], Optional[str], Optional[str], Optional[bool]]:
    """Pure: printed text of one field -> (status, code, value, proposed, shape_conforms).  Never fills a value from anywhere else."""
    if name == "passportNumber":
        return _read_number(text)
    shape = None
    if name in DATE_FIELDS:
        r = _read_date(text)
    elif name in NAME_FIELDS:
        r = _read_name(text)
    elif name == "sex":
        r = _read_sex(text)
    elif name == "nationality":
        r = _read_text(text, 3)
    elif name in PLACE_FIELDS:
        r = _read_text(text, 3)
    else:
        raise KeyError(name)
    return (*r, shape)


# location
def _same_row(lab: OcrLine, ln: OcrLine) -> bool:
    return abs(ln.cy - lab.cy) <= SAME_ROW_FRACTION * max(lab.height, 1.0)


def _locate(L: Lines, i: int, relation: str) -> Optional[int]:
    """Index of the value line for the label on line ``i``, or None.  Never returns a label line or the label line itself."""
    lab = L.lines[i]
    h = max(lab.height, 1.0)
    if relation in (GENERIC, SYNTHETIC_VALUE_BELOW):
        return L.below(i)
    cands: list[tuple[float, int]] = []
    for j, ln in enumerate(L.lines):
        if j == i or L.is_label(j) or not _same_row(lab, ln):
            continue
        if relation == SYNTHETIC_VALUE_RIGHT and ln.x0 >= lab.x1 - 0.5 * h:
            cands.append((ln.x0 - lab.x1, j))
        elif relation == SYNTHETIC_VALUE_LEFT and ln.x1 <= lab.x0 + 0.5 * h:
            cands.append((lab.x0 - ln.x1, j))
    return min(cands)[1] if cands else None


def extract_viz(lines: Sequence[OcrLine], aliases: Optional[Mapping[str, Iterable[str]]] = None, relation: str = GENERIC) -> VizResult:
    """Read every VIZ field from OCR lines.  ``relation`` must be GENERIC or one of the explicit SYNTHETIC_* mock-page relations."""
    if relation not in RELATIONS:
        raise ValueError(f"unknown relation {relation!r}")
    aliases = {k: tuple(v) for k, v in (aliases or default_aliases()).items()}
    visual = [ln for ln in lines if not looks_like_mrz(ln.text)]
    excluded = len(lines) - len(visual)
    L = Lines(visual, [a for v in aliases.values() for a in v])
    out: dict[str, VizField] = {}
    for name in VIZ_FIELDS:
        hit = L.find_label(aliases.get(name, ()))
        if hit is None:
            out[name] = VizField(name, MISSING, "LABEL_NOT_FOUND")
            continue
        if re.search(r"[A-Za-z0-9]", hit.remainder):
            text, score, where = hit.remainder, L.lines[hit.index].score, "SAME_LINE"
        else:
            j = _locate(L, hit.index, relation)
            if j is None or L.is_label(j):
                out[name] = VizField(name, MISSING, "VALUE_NOT_FOUND")
                continue
            text, score, where = L.lines[j].text, L.lines[j].score, relation
        status, code, value, proposed, shape = interpret(name, text)
        out[name] = VizField(name, status, code, value, proposed, round(float(score), 4), where, shape)
    return VizResult(out, relation, excluded)
