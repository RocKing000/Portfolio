"""Field-level VIZ/MRZ reconciliation.  Pure functions; no OCR, no I/O, no logging.  Evaluation-only: not wired into the live route.

Inputs are two INDEPENDENT readings: a `viz.VizResult` (printed fields) and a `mrz_source.MrzSource` (strict TD3 parse).  Each field
keeps both candidates side by side.  There is no shared "field value": nothing here writes the VIZ reading into the MRZ side or the MRZ
reading into the VIZ side, and a missing source is reported as missing, never as agreement.

Rules (docs/passport/PASSPORT_RECONCILIATION_RULES.md):
  1. Both sources read and equal under the documented field rule             -> MATCH
  2. Both read and different                                                  -> MISMATCH (both candidates preserved)
  3. One source unavailable                                                   -> VIZ_UNAVAILABLE / MRZ_UNAVAILABLE (never agreement)
  4. Neither available                                                        -> BOTH_UNAVAILABLE
  5. The mapping between the two representations is not documented            -> UNRESOLVED_MAPPING
  6. A value is only comparable after an uncertain repair/century/validity    -> AMBIGUOUS_VALUE
  7. The field exists on the page only (no MRZ counterpart)                   -> NO_MRZ_COUNTERPART (extension to the seven required outcomes)
  Character confusables (O/0, I/1 ...) are never treated as equal; a VIZ read that would only fit after such a substitution is
  AMBIGUOUS_VALUE if the substitution would reconcile it with the MRZ, MISMATCH if no reading would.
  Agreement is a consistency signal only.  It is not evidence that the document is genuine or unaltered, and a mismatch is not evidence of fraud.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from datetime import date
from typing import Mapping, Optional

from . import comparison, viz as vizmod
from .decision import REQUIRED_FIELDS
from .mrz import VALID, MrzResult
from .mrz_source import MrzSource

# field-level outcomes
MATCH, MISMATCH = "MATCH", "MISMATCH"
VIZ_UNAVAILABLE, MRZ_UNAVAILABLE, BOTH_UNAVAILABLE = "VIZ_UNAVAILABLE", "MRZ_UNAVAILABLE", "BOTH_UNAVAILABLE"
UNRESOLVED_MAPPING, AMBIGUOUS_VALUE = "UNRESOLVED_MAPPING", "AMBIGUOUS_VALUE"
NO_MRZ_COUNTERPART = "NO_MRZ_COUNTERPART"
OUTCOMES = (MATCH, MISMATCH, VIZ_UNAVAILABLE, MRZ_UNAVAILABLE, BOTH_UNAVAILABLE, UNRESOLVED_MAPPING, AMBIGUOUS_VALUE, NO_MRZ_COUNTERPART)
REVIEW_OUTCOMES = (MISMATCH, UNRESOLVED_MAPPING, AMBIGUOUS_VALUE)
INCOMPLETE_OUTCOMES = (VIZ_UNAVAILABLE, MRZ_UNAVAILABLE, BOTH_UNAVAILABLE)

# overall reconciliation result (separate from any OCR extraction status)
CONSISTENT = "RECONCILIATION_CONSISTENT"
REVIEW_REQUIRED = "RECONCILIATION_REVIEW_REQUIRED"
INCOMPLETE = "RECONCILIATION_INCOMPLETE"
ERROR = "RECONCILIATION_ERROR"
RESULTS = (CONSISTENT, REVIEW_REQUIRED, INCOMPLETE, ERROR)

# MRZ-side field status
MRZ_READ, MRZ_EMPTY, MRZ_UNRELIABLE, MRZ_UNAVAIL = "READ", "EMPTY", "UNRELIABLE", "UNAVAILABLE"

CHECKED_BY = {"passportNumber": "documentNumber", "dateOfBirth": "birthDate", "dateOfExpiry": "expiryDate"}   # which MRZ check digit covers a field
CROSS_CHECKED = REQUIRED_FIELDS
VIZ_ONLY = tuple(f for f in vizmod.VIZ_FIELDS if f not in CROSS_CHECKED)


def mask_number(value: Optional[str]) -> Optional[str]:
    """Diagnostic form of a passport number: first character and last two kept."""
    if value is None:
        return None
    return "***" if len(value) <= 4 else value[0] + "*" * (len(value) - 3) + value[-2:]


# models
@dataclass(frozen=True)
class FieldRecord:
    field: str
    required: bool
    viz_status: str
    viz_code: Optional[str]
    viz_confidence: Optional[float]
    viz_value: Optional[str] = field(repr=False)
    mrz_status: str = MRZ_UNAVAIL
    mrz_code: Optional[str] = None
    mrz_confidence: Optional[float] = None
    mrz_value: Optional[str] = field(default=None, repr=False)
    comparison_status: Optional[str] = None     # the status comparison.py returned, when it was consulted
    outcome: str = BOTH_UNAVAILABLE
    qualifier: Optional[str] = None             # e.g. MRZ_MAY_BE_TRUNCATED on a MATCH
    reasons: tuple[str, ...] = ()               # machine codes explaining a non-MATCH outcome
    signals: tuple[str, ...] = ()               # validation signals, kept separate from the outcome and from OCR confidence

    def public(self) -> dict:
        """No values."""
        return {"field": self.field, "required": self.required, "vizStatus": self.viz_status, "vizCode": self.viz_code, "vizConfidence": self.viz_confidence,
                "mrzStatus": self.mrz_status, "mrzCode": self.mrz_code, "mrzConfidence": self.mrz_confidence, "comparisonStatus": self.comparison_status,
                "outcome": self.outcome, "qualifier": self.qualifier, "reasons": list(self.reasons), "signals": list(self.signals)}

    def diagnostic(self) -> dict:
        """public() plus the passport number in MASKED form only; every other value stays out."""
        d = self.public()
        if self.field == "passportNumber":
            d["vizValueMasked"], d["mrzValueMasked"] = mask_number(self.viz_value), mask_number(self.mrz_value)
        return d


@dataclass(frozen=True)
class Reconciliation:
    result: str
    reasons: tuple[str, ...]
    fields: dict[str, FieldRecord]
    mrz_checks: dict[str, str] = field(default_factory=dict)
    mrz_status: str = "NOT_PRESENT"
    authenticity_assessed: bool = False         # constant: reconciliation never assesses authenticity or fraud

    def outcome(self, name: str) -> str:
        return self.fields[name].outcome

    def public(self) -> dict:
        return {"result": self.result, "reasons": list(self.reasons), "authenticityAssessed": self.authenticity_assessed, "mrzStatus": self.mrz_status,
                "mrzChecks": dict(self.mrz_checks), "fields": {k: v.public() for k, v in self.fields.items()}}

    def diagnostic(self) -> dict:
        return {**self.public(), "fields": {k: v.diagnostic() for k, v in self.fields.items()}}


# MRZ-side view
@dataclass(frozen=True)
class _MrzView:
    status: str
    code: Optional[str]
    value: Optional[str]


def _mrz_view(name: str, r: MrzResult) -> _MrzView:
    if not r.parsed:
        return _MrzView(MRZ_UNAVAIL, (r.issues[0] if r.issues else "MRZ_NOT_PRESENT"), None)
    if name == "passportNumber":
        v = r.document_number
    elif name == "surname":
        v = r.name.surname
    elif name == "givenNames":
        v = r.name.given_names
    elif name == "dateOfBirth":
        v = r.birth.raw
    elif name == "dateOfExpiry":
        v = r.expiry.raw
    elif name == "sex":
        v = r.sex
    elif name == "nationality":
        v = r.nationality
    else:
        raise KeyError(name)
    check = CHECKED_BY.get(name)
    if check and r.checks.get(check) != VALID:
        return _MrzView(MRZ_UNRELIABLE, f"CHECK_DIGIT_{r.checks.get(check)}", v)
    d = r.birth if name == "dateOfBirth" else (r.expiry if name == "dateOfExpiry" else None)
    if d is not None and not d.valid_calendar and not d.partial:
        return _MrzView(MRZ_UNRELIABLE, "MRZ_DATE_NOT_A_DATE", v)
    return _MrzView(MRZ_EMPTY if v in ("", None) else MRZ_READ, None, v)


def _agrees(name: str, candidate: str, r: MrzResult) -> bool:
    """Would ``candidate`` agree with the MRZ under the existing comparison rule?  Used only to classify an AMBIGUOUS VIZ read."""
    return comparison.compare({name: candidate}, r)[name].agrees


# one field
def _reconcile_field(name: str, vf: vizmod.VizField, src: MrzSource, cmp: Mapping[str, comparison.Comparison]) -> FieldRecord:
    required = name in CROSS_CHECKED
    base = dict(field=name, required=required, viz_status=vf.status, viz_code=vf.code, viz_confidence=vf.confidence, viz_value=vf.value)
    if not required:       # printed only: no MRZ counterpart, so there is nothing to reconcile and nothing to gate on
        return FieldRecord(**base, mrz_status="NOT_APPLICABLE", mrz_code="NO_MRZ_COUNTERPART", outcome=NO_MRZ_COUNTERPART)

    r = src.result
    mv = _mrz_view(name, r)
    base.update(mrz_status=mv.status, mrz_code=mv.code, mrz_confidence=src.confidence if r.parsed else None, mrz_value=mv.value or None)
    signals: list[str] = []
    if vf.shape_conforms is False:
        signals.append("VIZ_SHAPE_NOT_PROJECT_RULE")
    if name in CHECKED_BY and r.parsed:
        signals.append("MRZ_CHECK_DIGIT_" + r.checks.get(CHECKED_BY[name], "UNKNOWN"))

    def done(outcome: str, *reasons: str, cmp_status: Optional[str] = None, qualifier: Optional[str] = None) -> FieldRecord:
        return FieldRecord(**base, comparison_status=cmp_status, outcome=outcome, qualifier=qualifier, reasons=tuple(reasons), signals=tuple(signals))

    viz_absent = vf.status in (vizmod.MISSING, vizmod.UNREADABLE)
    mrz_absent = mv.status == MRZ_UNAVAIL
    if viz_absent and (mrz_absent or mv.status == MRZ_EMPTY):
        return done(BOTH_UNAVAILABLE, f"VIZ_{vf.code}", f"MRZ_{mv.code or 'EMPTY'}")
    if viz_absent:
        return done(VIZ_UNAVAILABLE, f"VIZ_{vf.code}")        # the MRZ value is NOT copied into the VIZ side
    if mrz_absent:
        return done(MRZ_UNAVAILABLE, f"MRZ_{mv.code}")        # the VIZ value is NOT copied into the MRZ side
    if vf.status == vizmod.INVALID:
        return done(AMBIGUOUS_VALUE, f"VIZ_{vf.code}")
    if mv.status == MRZ_UNRELIABLE:
        if vf.status == vizmod.AMBIGUOUS:
            signals.append("VIZ_AMBIGUOUS_TOO")
        return done(AMBIGUOUS_VALUE, f"MRZ_{mv.code}")
    if vf.status == vizmod.AMBIGUOUS:
        cands = [c for c in (vf.value, vf.proposed) if c]
        if any(_agrees(name, c, r) for c in cands):
            signals.append("VIZ_SUBSTITUTION_PROPOSAL_WOULD_AGREE_WITH_MRZ")
            return done(AMBIGUOUS_VALUE, f"VIZ_{vf.code}")
        return done(MISMATCH, "NO_READING_OF_THE_VIZ_VALUE_AGREES_WITH_THE_MRZ")

    c = cmp[name]                                    # existing comparison.py verdict on two READ values
    if c.status == comparison.DISAGREE:
        return done(MISMATCH, "VIZ_MRZ_DISAGREE", cmp_status=c.status)
    if c.status == comparison.UNRESOLVED_MAPPING:
        return done(UNRESOLVED_MAPPING, "MAPPING_NOT_DOCUMENTED", cmp_status=c.status)
    if c.status in (comparison.AGREE, comparison.AGREE_PREFIX):
        qualifier = "MRZ_MAY_BE_TRUNCATED" if c.status == comparison.AGREE_PREFIX else None
        if name in ("dateOfBirth", "dateOfExpiry"):    # comparison.py compares YY/MM/DD only (it never guesses a century): the VIZ year is checked here
            d = r.birth if name == "dateOfBirth" else r.expiry
            years = {int(x[:4]) for x in d.candidates}
            viz_year = int(vf.value[-4:])
            if viz_year in years and len(d.candidates) == 1:
                return done(MATCH, cmp_status=c.status)
            signals.append("VIZ_YEAR_AMONG_MRZ_CENTURY_CANDIDATES" if viz_year in years else "VIZ_YEAR_NOT_AMONG_MRZ_CENTURY_CANDIDATES")
            return done(AMBIGUOUS_VALUE, "MRZ_CENTURY_AMBIGUOUS" if viz_year in years else "VIZ_YEAR_OUTSIDE_MRZ_PLAUSIBLE_CANDIDATES", cmp_status=c.status)
        return done(MATCH, cmp_status=c.status, qualifier=qualifier)
    return done(AMBIGUOUS_VALUE, f"UNEXPECTED_COMPARISON_STATUS_{c.status}", cmp_status=c.status)     # fail safe: never agreement


# whole page
def reconcile(viz_result: vizmod.VizResult, mrz_source: MrzSource, *, technical_failure: Optional[str] = None) -> Reconciliation:
    """Reconcile one page.  ``technical_failure`` (a short code from the caller, e.g. an OCR engine error) yields RECONCILIATION_ERROR:
    a processing failure is never mistaken for a document contradiction, and no field is reported."""
    if technical_failure:
        return Reconciliation(ERROR, (f"TECHNICAL_FAILURE:{technical_failure}",), {}, {}, "NOT_PRESENT")
    try:
        viz_for_compare = {n: (f.value if f.status == vizmod.READ else None) for n, f in viz_result.fields.items()}
        cmp = comparison.compare(viz_for_compare, mrz_source.result) if mrz_source.result.parsed else {}
        records = {n: _reconcile_field(n, viz_result.fields[n], mrz_source, cmp) for n in vizmod.VIZ_FIELDS}
    except Exception as exc:  # noqa: BLE001  (class name only: an exception message could carry document text)
        return Reconciliation(ERROR, (f"TECHNICAL_FAILURE:{type(exc).__name__}",), {}, {}, "NOT_PRESENT")

    r = mrz_source.result
    reasons: list[str] = []
    review = incomplete = False
    for n in CROSS_CHECKED:
        o = records[n].outcome
        if o in REVIEW_OUTCOMES:
            review = True
            reasons.append(f"{o}:{n}")
        elif o in INCOMPLETE_OUTCOMES:
            incomplete = True
            reasons.append(f"{o}:{n}")
    if r.parsed:
        for k, grade in r.checks.items():
            if grade != VALID:
                review = True
                reasons.append(f"MRZ_CHECK_{grade}:{k}")
        if r.issues and any(i in r.issues for i in ("SEX_NOT_M_F_OR_FILLER",)):
            reasons.append("MRZ_SEX_CHARACTER_NOT_ALLOWED")
    elif mrz_source.located:
        reasons.append("MRZ_STRUCTURE_INVALID:" + (r.issues[0] if r.issues else "UNKNOWN"))
    else:
        reasons.append("MRZ_NOT_FOUND")
    if mrz_source.repair_proposed:
        review = True
        reasons.append("MRZ_REPAIR_PROPOSED")        # a proposal was computed; the values compared above are the STRICT reading
    result = REVIEW_REQUIRED if review else (INCOMPLETE if incomplete else CONSISTENT)
    return Reconciliation(result, tuple(dict.fromkeys(reasons)), records, dict(r.checks), r.status)
