"""The identification decision: which document is this, which page of it, and may it be used here.

Pure functions over recognised text. No image, no engine, no network, no state, no hint. The decision is deliberately
conservative: whenever the text does not single out one answer it says so (UNCERTAIN_*) instead of picking one.

Confidence values and the near-tie rule are INHERITED from the document catalogue and ``field_extraction/classify.py``
(``catalogue.high``, ``min_score``, ``strong_score``, a runner-up within 1.0 of the leader halves the confidence). They were
never calibrated. They are reported as such (``POLICY``) and tests pin them to the classifier so that they cannot drift
unnoticed. No new threshold is introduced here (decision AD-5).
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Mapping, Optional, Sequence

from app.schemas.identification import ExpectedPage, Operation, Outcome
from modules.catalogue import Catalogue
from modules.document_classification.provider import identify_page
from modules.field_extraction.classify import classify, is_address_page

RULE_SET_VERSION = "identify-rules/1"
POLICY_VERSION = "identify-policy/1-inherited-uncalibrated"
THRESHOLD_SOURCE = "catalogue thresholds and classify.py margin rule; inherited, never calibrated"

# Inherited from modules/field_extraction/classify.py (the "ambiguous between two types" rule). Not new values.
NEAR_TIE_MARGIN = 1.0
NEAR_TIE_PENALTY = 0.5

# The only page codes the existing page rules can produce, and the role each stands for in a route.
PAGE_CODE_ROLE: dict[str, tuple[str, str]] = {
    "AADHAAR_FRONT": ("AADHAAR", "FRONT"),
    "AADHAAR_BACK": ("AADHAAR", "BACK"),
    "PASSPORT_INFO": ("PASSPORT", "INFO_PAGE"),
    "PASSPORT_ADDRESS": ("PASSPORT", "ADDRESS_PAGE"),
}


@dataclass(frozen=True)
class TypeResolution:
    kind: str  # CONFIDENT | NONE | TIE | NEAR_TIE | LOW_CONFIDENCE
    best: Optional[str]
    confidence: float


def resolve_type(scores: Mapping[str, float], *, min_score: float, strong_score: float, high: float) -> TypeResolution:
    """One document type, or the reason there is none. A tie never resolves to one of the tied types."""
    if not scores:
        return TypeResolution("NONE", None, 0.0)
    top = max(scores.values())
    if top < min_score:
        return TypeResolution("NONE", None, round(min(1.0, top / strong_score), 3))
    tied = sorted(k for k, v in scores.items() if v == top)
    if len(tied) > 1:
        return TypeResolution("TIE", None, round(min(1.0, top / strong_score), 3))
    best = tied[0]
    runner_up = max((v for k, v in scores.items() if k != best), default=0.0)
    penalty = NEAR_TIE_PENALTY if runner_up >= top - NEAR_TIE_MARGIN else 1.0
    confidence = round(min(1.0, top / strong_score) * penalty, 3)
    if penalty != 1.0:
        return TypeResolution("NEAR_TIE", best, confidence)
    return TypeResolution("CONFIDENT" if confidence >= high else "LOW_CONFIDENCE", best, confidence)


@dataclass(frozen=True)
class Decision:
    outcome: Outcome
    document_type: Optional[str] = None
    page_role: Optional[str] = None
    type_basis: Optional[str] = None
    role_basis: Optional[str] = None
    confidence: Optional[float] = None
    scores: dict[str, float] = field(default_factory=dict)
    warnings: list[str] = field(default_factory=list)


def decide(texts: Sequence[str], *, catalogue: Catalogue, permitted_roles: Mapping[str, Sequence[str]],
           operation: Operation, expected: Optional[ExpectedPage] = None) -> Decision:
    """``permitted_roles`` holds exactly the types the workflow accepts, each with its roles, primary page first."""
    if not any(t.strip() for t in texts):
        return Decision(Outcome.UNCERTAIN_TYPE, warnings=["NO_DOCUMENT_TEXT"])

    scores = dict(classify(texts, catalogue).scores)  # the classifier's own pick is ignored: only its scores are used
    resolution = resolve_type(scores, min_score=catalogue.min_score, strong_score=catalogue.strong_score, high=catalogue.high)
    warnings: list[str] = []
    document_type: Optional[str] = None
    type_basis: Optional[str] = None
    role: Optional[str] = None
    role_basis: Optional[str] = None
    confidence: Optional[float] = None

    if resolution.kind == "CONFIDENT":
        document_type, type_basis, confidence = resolution.best, "CLASSIFIER", resolution.confidence
    elif (resolution.kind in ("NONE", "LOW_CONFIDENCE") and resolution.best in (None, "PASSPORT")
          and is_address_page(list(texts))):
        # The passport address page prints almost nothing the classifier looks for, so it is recognised by its own rule.
        document_type, type_basis, role, role_basis = "PASSPORT", "PAGE_RULE", "ADDRESS_PAGE", "PAGE_RULE"
    else:
        outcome, warning = {
            "NONE": (Outcome.UNSUPPORTED_DOCUMENT, "NO_CATALOGUE_MATCH"),
            "TIE": (Outcome.UNCERTAIN_TYPE, "TIE_BETWEEN_TYPES"),
            "NEAR_TIE": (Outcome.UNCERTAIN_TYPE, "NEAR_TIE_BETWEEN_TYPES"),
            "LOW_CONFIDENCE": (Outcome.UNCERTAIN_TYPE, "LOW_CLASSIFICATION_CONFIDENCE"),
        }[resolution.kind]
        return Decision(outcome, confidence=resolution.confidence, scores=scores, warnings=[warning])

    def result(outcome: Outcome, **kw) -> Decision:
        return Decision(outcome, document_type=document_type, page_role=kw.get("page_role", role), type_basis=type_basis,
                        role_basis=kw.get("role_basis", role_basis), confidence=confidence, scores=scores,
                        warnings=kw.get("warnings", warnings))

    if document_type not in permitted_roles:
        return result(Outcome.NOT_ACCEPTED_BY_WORKFLOW, page_role=None, role_basis=None, warnings=["TYPE_NOT_ACCEPTED"])

    if operation is Operation.ADDITIONAL_PAGE and expected is not None and document_type != expected.document_type:
        return result(Outcome.PAGE_TYPE_MISMATCH, page_role=None, role_basis=None)

    if role is None:
        code, _ = identify_page(document_type, list(texts))
        found = PAGE_CODE_ROLE.get(code or "")
        if found is not None and found[0] == document_type:
            role, role_basis = found[1], "PAGE_RULE"
        elif len(permitted_roles[document_type]) == 1:
            # A route with a single page has nothing to tell apart: the page is that page.
            role, role_basis = permitted_roles[document_type][0], "IMPLIED_SINGLE_PAGE_ROUTE"
        else:
            return result(Outcome.UNCERTAIN_ROLE, page_role=None, role_basis=None, warnings=["PAGE_ROLE_NOT_ESTABLISHED"])

    if role not in permitted_roles[document_type]:
        return result(Outcome.ROLE_NOT_IN_ROUTE, page_role=role, role_basis=role_basis, warnings=["ROLE_NOT_PERMITTED"])

    if operation is Operation.ADDITIONAL_PAGE and expected is not None:
        if role != expected.role:
            return result(Outcome.PAGE_ROLE_MISMATCH, page_role=role, role_basis=role_basis)
    elif role != permitted_roles[document_type][0]:
        # PRIMARY_FIRST: the route starts at its primary page. A valid later page is recognised, not refused as unknown.
        return result(Outcome.PRIMARY_PAGE_REQUIRED, page_role=role, role_basis=role_basis)

    return result(Outcome.IDENTIFIED, page_role=role, role_basis=role_basis)
