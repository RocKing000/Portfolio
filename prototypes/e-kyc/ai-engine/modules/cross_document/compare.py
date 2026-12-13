"""Cross-document comparison of already-extracted fields (D8 layer CROSS_DOCUMENT).

Pure and deterministic: no OCR, no I/O, no logging, no scores, no thresholds. It compares what several documents of one
case say about the holder. Agreement is a consistency signal only; it never shows that any document is genuine, and a
conflict is not by itself evidence of fraud.

Rules (conservative on purpose; anything that is not an exact agreement or a clear contradiction goes to a person):

* Only values the caller marks USABLE are compared. Nothing is repaired, completed or guessed.
* Names: case, punctuation and repeated spaces are ignored. Exact token sequence = agreement. Different order, spacing,
  initials, a missing name part or a one-character spelling difference = INCONCLUSIVE. Anything else = conflict.
  Only A-Z names are read; other characters or digits make the value unusable.
* Date of birth: ISO dates; any difference is a conflict. A year of birth alone can contradict but never confirm.
* Gender: MALE/FEMALE/TRANSGENDER conflict when different; X (unspecified) is INCONCLUSIVE.
* Relative's name: compared as a conflict only between the same stated relation (father/father, mother/mother,
  spouse/spouse). "S/D/W of" and voter "relative" fields state no relation: a different name there is INCONCLUSIVE.
* Address: only exact agreement passes. A difference is never a conflict (people move; layouts differ).
* Name and date of birth must be usable on every document for those fields to pass. Gender, relative and address are
  optional: a document with no value is left out, a document with an uncertain value blocks the pass.
"""
from __future__ import annotations

import re
import unicodedata
from dataclasses import dataclass
from datetime import date
from typing import Iterable, Optional, Sequence

from app.schemas.programme_contracts import AssuranceLayer, CheckOutcome, ReasonCategory
from modules.catalogue import Catalogue, load_catalogue

ROUTE_ID = "cross-document-field-consistency"
ROUTE_VERSION = "1"
PROVIDER = "ekyc-cross-document-rules"
LAYER = AssuranceLayer.CROSS_DOCUMENT
USABLE = "USABLE"

FULL_NAME, DATE_OF_BIRTH, GENDER = "person.full_name", "person.date_of_birth", "person.gender"
RELATIVE_NAME, ADDRESS = "person.relative_name", "person.address"
_YEAR_OF_BIRTH = "person.year_of_birth"
COMPARED_KEYS = (FULL_NAME, DATE_OF_BIRTH, GENDER, RELATIVE_NAME, ADDRESS)
CORE_KEYS = (FULL_NAME, DATE_OF_BIRTH)

_LABELS = {FULL_NAME: "name", DATE_OF_BIRTH: "date of birth", GENDER: "gender",
           RELATIVE_NAME: "parent or guardian name", ADDRESS: "address"}
_RELATIONS = {"fatherName": "FATHER", "motherName": "MOTHER", "spouseName": "SPOUSE", "relativeName": None}

# pair results
_MATCH, _PARTIAL, _DIFFERENT = "MATCH", "PARTIAL", "DIFFERENT"

# reason codes
VALUES_AGREE = "VALUES_AGREE"
VALUES_CONFLICT = "VALUES_CONFLICT"
ORDER_DIFFERS = "ORDER_DIFFERS"
SPACING_DIFFERS = "SPACING_DIFFERS"
INITIALS_OR_MISSING_PART = "INITIALS_OR_MISSING_PART"
NEAR_SPELLING = "NEAR_SPELLING"
YEAR_ONLY = "YEAR_ONLY"
GENDER_UNSPECIFIED = "GENDER_UNSPECIFIED"
ADDRESS_DIFFERS = "ADDRESS_DIFFERS"
RELATION_NOT_COMPARABLE = "RELATION_NOT_COMPARABLE"
INSUFFICIENT_DATA = "INSUFFICIENT_DATA"
VALUE_NOT_USABLE = "VALUE_NOT_USABLE"

_EXPLAIN = {
    VALUES_AGREE: "the values agree",
    VALUES_CONFLICT: "the values contradict each other",
    ORDER_DIFFERS: "the same name parts are in a different order",
    SPACING_DIFFERS: "the names differ only in spacing",
    INITIALS_OR_MISSING_PART: "one name uses initials or leaves a part out",
    NEAR_SPELLING: "the names differ by one character",
    YEAR_ONLY: "only the year of birth could be compared",
    GENDER_UNSPECIFIED: "one document leaves the gender unspecified",
    ADDRESS_DIFFERS: "the addresses are not written identically",
    RELATION_NOT_COMPARABLE: "the names differ but the documents do not state the same relation",
    INSUFFICIENT_DATA: "fewer than two documents give a value that can be compared",
    VALUE_NOT_USABLE: "a document has no usable value for this field",
}


@dataclass(frozen=True)
class FieldInput:
    name: str                       # registry field name, e.g. "fatherName"
    value: Optional[str]
    status: str                     # USABLE | AMBIGUOUS | UNAVAILABLE, as reported by document analysis


@dataclass(frozen=True)
class DocumentInput:
    ref: str                        # caller's reference; echoed back, never used in explanations
    document_type: str
    fields: tuple[FieldInput, ...]
    simulated: bool = False


@dataclass(frozen=True)
class FieldComparison:
    canonical_key: str
    outcome: CheckOutcome
    reasons: tuple[str, ...]
    compared_refs: tuple[str, ...]
    uncompared_refs: tuple[str, ...]  # documents that should or could have given a value but gave none usable
    explanation: str


@dataclass(frozen=True)
class CrossDocumentResult:
    outcome: CheckOutcome
    reason_category: Optional[ReasonCategory]
    explanation: str
    fields: tuple[FieldComparison, ...]
    unsupported_refs: tuple[str, ...]
    simulated: bool

    def field(self, canonical_key: str) -> FieldComparison:
        return next(f for f in self.fields if f.canonical_key == canonical_key)


# normalisation: each returns None when the value cannot be read, never a corrected value
def normalise_name(value: str) -> Optional[tuple[str, ...]]:
    text = unicodedata.normalize("NFKC", value).upper()
    text = re.sub(r"['’`]", "", text)
    text = re.sub(r"[.,\-]", " ", text)
    if not re.fullmatch(r"[A-Z\s]*", text):
        return None
    tokens = tuple(text.split())
    return tokens if len("".join(tokens)) >= 2 else None


def _normalise_date(value: str) -> Optional[tuple[int, Optional[str]]]:
    v = value.strip()
    if not re.fullmatch(r"(19|20)[0-9]{2}-[0-9]{2}-[0-9]{2}", v):
        return None
    try:
        date.fromisoformat(v)
    except ValueError:
        return None
    return int(v[:4]), v


def _normalise_year(value: str) -> Optional[tuple[int, Optional[str]]]:
    v = value.strip()
    return (int(v), None) if re.fullmatch(r"(19|20)[0-9]{2}", v) else None


def _normalise_gender(value: str) -> Optional[str]:
    return {"M": "MALE", "MALE": "MALE", "F": "FEMALE", "FEMALE": "FEMALE", "T": "TRANSGENDER",
            "TRANSGENDER": "TRANSGENDER", "X": "UNSPECIFIED"}.get(value.strip().upper())


def _normalise_address(value: str) -> Optional[tuple[str, ...]]:
    tokens = tuple(re.findall(r"[^\W_]+", unicodedata.normalize("NFKC", value).upper()))
    return tokens or None


# pair comparison: (MATCH | PARTIAL | DIFFERENT, reason code)
def _initials_align(short: Sequence[str], long: Sequence[str]) -> bool:
    """Every token of ``short`` is a token of ``long``, or an initial of one (either way round), each used once."""
    free = list(long)
    pending = []
    for t in short:
        if t in free:
            free.remove(t)
        else:
            pending.append(t)
    for t in pending:
        hit = next((u for u in free if (len(t) == 1 or len(u) == 1) and t[0] == u[0]), None)
        if hit is None:
            return False
        free.remove(hit)
    return True


def _split_initial_groups(tokens: Sequence[str]) -> tuple[str, ...]:
    """"KR" may be the initials K and R."""
    return tuple(c for t in tokens for c in (t if 2 <= len(t) <= 3 else (t,)))


def _one_edit(a: str, b: str) -> bool:
    if abs(len(a) - len(b)) > 1:
        return False
    if len(a) == len(b):
        diff = [i for i in range(len(a)) if a[i] != b[i]]
        return len(diff) == 1 or (len(diff) == 2 and diff[1] == diff[0] + 1
                                  and a[diff[0]] == b[diff[1]] and a[diff[1]] == b[diff[0]])
    short, long = sorted((a, b), key=len)
    return any(long[:i] + long[i + 1:] == short for i in range(len(long)))


def compare_names(a: tuple[str, ...], b: tuple[str, ...]) -> tuple[str, str]:
    if a == b:
        return _MATCH, VALUES_AGREE
    if sorted(a) == sorted(b):
        return _PARTIAL, ORDER_DIFFERS
    if "".join(a) == "".join(b):
        return _PARTIAL, SPACING_DIFFERS
    short, long = sorted((a, b), key=len)
    grouped = any(x != y and len(x) == len(y) and _initials_align(x, y)
                  for x, y in ((_split_initial_groups(a), b), (a, _split_initial_groups(b))))
    if _initials_align(short, long) or grouped:
        return _PARTIAL, INITIALS_OR_MISSING_PART
    for x, y in (("".join(a), "".join(b)), ("".join(sorted(a)), "".join(sorted(b)))):
        if min(len(x), len(y)) >= 4 and _one_edit(x, y):
            return _PARTIAL, NEAR_SPELLING
    return _DIFFERENT, VALUES_CONFLICT


def _compare_birth(a: tuple[int, Optional[str]], b: tuple[int, Optional[str]]) -> tuple[str, str]:
    if a[0] != b[0] or (a[1] and b[1] and a[1] != b[1]):
        return _DIFFERENT, VALUES_CONFLICT
    return (_MATCH, VALUES_AGREE) if a[1] and b[1] else (_PARTIAL, YEAR_ONLY)


def _compare_gender(a: str, b: str) -> tuple[str, str]:
    if "UNSPECIFIED" in (a, b):
        return _PARTIAL, GENDER_UNSPECIFIED
    return (_MATCH, VALUES_AGREE) if a == b else (_DIFFERENT, VALUES_CONFLICT)


def _compare_address(a: tuple[str, ...], b: tuple[str, ...]) -> tuple[str, str]:
    return (_MATCH, VALUES_AGREE) if a == b else (_PARTIAL, ADDRESS_DIFFERS)


def _compare_relative(a: tuple, b: tuple) -> Optional[tuple[str, str]]:
    (rel_a, name_a), (rel_b, name_b) = a, b
    if rel_a and rel_b and rel_a != rel_b:
        return None  # a father and a mother are not expected to share a name: nothing to compare
    result = compare_names(name_a, name_b)
    if result[0] == _DIFFERENT and not (rel_a and rel_b):
        return _PARTIAL, RELATION_NOT_COMPARABLE
    return result


_PAIR = {FULL_NAME: compare_names, DATE_OF_BIRTH: _compare_birth, GENDER: _compare_gender,
         RELATIVE_NAME: _compare_relative, ADDRESS: _compare_address}


def _values(doc: DocumentInput, key: str, specs: dict) -> tuple[list, bool]:
    """(usable normalised values, True if a value is present but cannot be used) of one document for one key."""
    values, doubtful = [], False
    wanted = (DATE_OF_BIRTH, _YEAR_OF_BIRTH) if key == DATE_OF_BIRTH else (key,)
    for f in doc.fields:
        canonical = specs[f.name].canonical_key
        if canonical not in wanted or f.value is None or not f.value.strip():
            continue
        parsed = None
        if f.status == USABLE:
            if canonical == FULL_NAME:
                parsed = normalise_name(f.value)
            elif canonical == DATE_OF_BIRTH:
                parsed = _normalise_date(f.value)
            elif canonical == _YEAR_OF_BIRTH:
                parsed = _normalise_year(f.value)
            elif canonical == GENDER:
                parsed = _normalise_gender(f.value)
            elif canonical == ADDRESS:
                parsed = _normalise_address(f.value)
            else:
                name = normalise_name(f.value)
                parsed = None if name is None else (_RELATIONS.get(f.name), name)
        if parsed is None:
            doubtful = True
        else:
            values.append(parsed)
    if key == DATE_OF_BIRTH and any(v[1] for v in values):
        # A full date makes the same document's year redundant; a disagreeing year makes the document's own reading doubtful.
        full = [v for v in values if v[1]]
        if any(v[0] != full[0][0] for v in values):
            return [], True
        values = full
    return values, doubtful


def _compare_field(key: str, docs: Sequence[tuple[DocumentInput, dict]]) -> FieldComparison:
    usable: list[tuple[str, list]] = []
    uncompared: list[str] = []
    for doc, specs in docs:
        values, doubtful = _values(doc, key, specs)
        if values:
            usable.append((doc.ref, values))
        if doubtful or (not values and key in CORE_KEYS):
            uncompared.append(doc.ref)

    results: list[tuple[str, str]] = []
    compared: set[str] = set()
    for i, (ref_a, values_a) in enumerate(usable):
        for ref_b, values_b in usable[i + 1:]:
            pair = [r for a in values_a for b in values_b if (r := _PAIR[key](a, b)) is not None]
            # "S/D/W of" may name any of the relatives another document lists: once it matches one of them, the others
            # are not an open question.
            if any(result == _MATCH for result, _ in pair):
                pair = [r for r in pair if r[1] != RELATION_NOT_COMPARABLE]
            if pair:
                results.extend(pair)
                compared.update((ref_a, ref_b))

    def codes(kind: str) -> list[str]:
        return sorted({code for result, code in results if result == kind})

    if codes(_DIFFERENT):
        outcome, reasons = CheckOutcome.FAILED, codes(_DIFFERENT) + codes(_PARTIAL)
    elif codes(_PARTIAL):
        outcome, reasons = CheckOutcome.INCONCLUSIVE, codes(_PARTIAL)
    elif not results:
        outcome, reasons = CheckOutcome.INCONCLUSIVE, [INSUFFICIENT_DATA]
    elif uncompared:
        outcome, reasons = CheckOutcome.INCONCLUSIVE, []
    else:
        outcome, reasons = CheckOutcome.PASSED, [VALUES_AGREE]
    if uncompared:
        reasons = reasons + [VALUE_NOT_USABLE]
    text = "; ".join(_EXPLAIN[c] for c in reasons)
    return FieldComparison(key, outcome, tuple(reasons), tuple(d.ref for d, _ in docs if d.ref in compared),
                           tuple(uncompared), f"{_LABELS[key].capitalize()}: {text}.")


def compare_documents(documents: Iterable[DocumentInput], catalogue: Optional[Catalogue] = None) -> CrossDocumentResult:
    """Compare the documents of ONE case. Raises ValueError for a duplicate reference or a field the registry does not
    define for that document type (messages carry no values)."""
    cat = catalogue or load_catalogue()
    documents = list(documents)
    if len({d.ref for d in documents}) != len(documents):
        raise ValueError("document references must be unique")
    supported: list[tuple[DocumentInput, dict]] = []
    unsupported: list[str] = []
    for doc in documents:
        spec = cat.documents.get(doc.document_type)
        if spec is None:
            unsupported.append(doc.ref)
            continue
        specs = {f.name: f for f in spec.fields}
        names = [f.name for f in doc.fields]
        if len(set(names)) != len(names) or not set(names) <= set(specs):
            raise ValueError("a document has a repeated field or a field its type does not define")
        supported.append((doc, specs))

    fields = tuple(_compare_field(k, supported) for k in COMPARED_KEYS) if len(supported) >= 2 else ()
    simulated = any(d.simulated for d in documents)
    category = None
    if simulated:
        outcome = CheckOutcome.SIMULATED
        explanation = "At least one input is simulated; the comparison cannot count towards any decision."
        fields = tuple(FieldComparison(f.canonical_key, CheckOutcome.SIMULATED, f.reasons, f.compared_refs,
                                       f.uncompared_refs, f.explanation) for f in fields)
    elif len(supported) < 2 and unsupported:
        outcome, category = CheckOutcome.UNSUPPORTED, ReasonCategory.UNSUPPORTED_CASE
        explanation = "A document type is not supported and fewer than two supported documents remain."
    elif len(supported) < 2:
        outcome = CheckOutcome.INCONCLUSIVE
        explanation = "At least two documents are needed for a comparison."
    else:
        failed = [f for f in fields if f.outcome is CheckOutcome.FAILED]
        open_fields = [f for f in fields if f.outcome is not CheckOutcome.PASSED
                       and (f.canonical_key in CORE_KEYS or f.reasons != (INSUFFICIENT_DATA,))]
        if failed:
            outcome, category = CheckOutcome.FAILED, ReasonCategory.DATA_CONFLICT
            explanation = f"The documents conflict on: {', '.join(_LABELS[f.canonical_key] for f in failed)}."
        elif open_fields or unsupported:
            outcome = CheckOutcome.INCONCLUSIVE
            what = [_LABELS[f.canonical_key] for f in open_fields] + (["an unsupported document"] if unsupported else [])
            explanation = f"Consistency could not be established for: {', '.join(what)}."
        else:
            outcome = CheckOutcome.PASSED
            explanation = ("Name and date of birth agree on every document and no compared field differs. "
                           "Consistency does not show that any document is genuine.")
    return CrossDocumentResult(outcome, category, explanation, fields, tuple(unsupported), simulated)
