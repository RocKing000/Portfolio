"""Provisional processing outcome for an Indian passport data page.  Pure function; contains NO numeric confidence threshold.

EXTRACTION_COMPLETE means required fields were extracted and the checks below passed.  It does NOT mean the passport is authentic,
that the holder is who they claim to be, or that the document is unaltered.  There is no automatic rejection outcome: low OCR
confidence on its own can only ever route to recapture or manual review.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from datetime import date
from typing import Iterable, Mapping, Optional

from .comparison import Comparison
from .mrz import MrzResult

EXTRACTION_COMPLETE = "EXTRACTION_COMPLETE"
RECAPTURE_REQUIRED = "RECAPTURE_REQUIRED"
MANUAL_REVIEW_REQUIRED = "MANUAL_REVIEW_REQUIRED"
PROCESSING_ERROR = "PROCESSING_ERROR"
UNSUPPORTED_LAYOUT = "UNSUPPORTED_OR_UNRESOLVED_LAYOUT"

REQUIRED_FIELDS = ("passportNumber", "surname", "givenNames", "dateOfBirth", "dateOfExpiry", "sex", "nationality")


@dataclass(frozen=True)
class Decision:
    outcome: str
    reasons: tuple[str, ...]
    authenticity_assessed: bool = False      # constant: this component never assesses authenticity


def decide(*, layout_profile: Optional[str], extracted: Mapping[str, Optional[str]], mrz: MrzResult,
           comparisons: Mapping[str, Comparison], capture_issues: Iterable[str] = (), processing_error: bool = False,
           today: Optional[date] = None) -> Decision:
    today = today or date.today()
    if processing_error:
        return Decision(PROCESSING_ERROR, ("PROCESSING_ERROR",))
    issues = tuple(capture_issues)
    missing = [f for f in REQUIRED_FIELDS if not extracted.get(f)]

    # An image problem that leaves required fields unread makes another capture useful.
    if issues and (missing or not mrz.parsed):
        return Decision(RECAPTURE_REQUIRED, tuple(dict.fromkeys(issues)) + tuple(f"FIELD_NOT_READ:{f}" for f in missing))

    reasons: list[str] = []
    if layout_profile in (None, UNSUPPORTED_LAYOUT):
        reasons.append(UNSUPPORTED_LAYOUT)
    reasons += [f"FIELD_MISSING:{f}" for f in missing]
    if not mrz.parsed:
        reasons.append("MRZ_NOT_PARSED:" + (mrz.issues[0] if mrz.issues else "UNKNOWN"))
    else:
        if mrz.repairs:
            reasons.append("MRZ_CHARACTERS_REPAIRED")
        reasons += [i for i in mrz.issues if i.startswith("CHECK_")]
        if mrz.issuing_state != "IND":
            reasons.append("MRZ_ISSUER_NOT_IND")
        for d, name in ((mrz.birth, "BIRTH"), (mrz.expiry, "EXPIRY")):
            if d is not None and d.ambiguous:
                reasons.append(f"{name}_CENTURY_AMBIGUOUS")
        if mrz.expiry is not None and mrz.expiry.iso and mrz.expiry.iso < today.isoformat():
            reasons.append("DOCUMENT_EXPIRED")
    for fld, c in comparisons.items():
        if c.status == "DISAGREE":
            reasons.append(f"VIZ_MRZ_DISAGREE:{fld}")
        elif c.status in ("UNRESOLVED_MAPPING", "MRZ_UNRELIABLE"):
            reasons.append(f"VIZ_MRZ_UNRESOLVED:{fld}")
    if issues:
        reasons += list(issues)           # capture issues with all required fields read: a person looks, nothing is rejected
    if reasons:
        return Decision(MANUAL_REVIEW_REQUIRED, tuple(dict.fromkeys(reasons)))
    return Decision(EXTRACTION_COMPLETE, ())
