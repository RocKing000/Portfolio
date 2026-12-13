"""Document analysis pipeline:

    decode/validate -> preprocess -> OCR -> classify -> extract -> validate -> confidence -> structured result

Runs synchronously (called from a worker thread). No temporary files. Recognised text leaves this module only when the
caller asks for it (``include_text``), only for documents with ``fullText`` in the registry, and never with a full Aadhaar
number in it (modules/ocr/text_masking.py). Nothing here logs values or text.
"""
from __future__ import annotations

import logging
import time
from dataclasses import dataclass, field
from datetime import date
from typing import Optional

from modules.catalogue import Catalogue, DocumentSpec
from modules.document_validation import expiry as expiry_rules
from modules.document_validation.validators import (
    INVALID_FORMAT,
    CHECKSUM_FAILED,
    MISSING,
    NOT_APPLICABLE,
    UNCERTAIN,
    VALID,
    VALIDATORS,
)
from modules.field_extraction.classify import classify, is_address_page
from modules.field_extraction.extractors import EXTRACTORS, Candidate, Extraction
from modules.field_extraction.text import Lines
from modules.image_preprocessing.preprocess import PreprocessOptions, Quality, preprocess, rotate
from modules.ocr.engines import OcrEngine, OcrOutput
from modules.ocr.text_masking import TextLine, build_lines, mask_aadhaar_numbers
from modules.passport import runtime as passport

log = logging.getLogger("ekyc.ocr")

# 1.1: action REJECT, rejectReasons, expiry (rule R1)
# 1.2: field status/source/reconciliation/candidates, fieldNotes, page text, registryVersion; mandatory uncertainty is
#      MANUAL_REVIEW (not RETRY) for documents whose registry uncertaintyPolicy is HUMAN_REVIEW.
SCHEMA_VERSION = "ocr-result/1.2"
USABLE, AMBIGUOUS, UNAVAILABLE = "USABLE", "AMBIGUOUS", "UNAVAILABLE"
HIGH, MEDIUM, LOW = "HIGH", "MEDIUM", "LOW"
PROCEED, MANUAL_REVIEW, RETRY, REJECT = "PROCEED", "MANUAL_REVIEW", "RETRY", "REJECT"
# Review reasons that make any reading of the document unreliable: an expiry date is never established with them.
_UNRELIABLE_CONTEXT = ("CLASSIFICATION_UNCERTAIN", "DOCUMENT_TYPE_MISMATCH", "IMAGE_GLARE")


@dataclass
class SideInput:
    side: str  # FRONT | BACK
    raw: bytes


@dataclass
class FieldResult:
    name: str
    label: str
    value: Optional[str]
    ocr_confidence: float
    extraction_confidence: float
    band: str
    validation_status: str
    validation_code: Optional[str]
    required: bool
    sensitivity: str
    side: Optional[str]
    canonical_key: str = ""
    status: str = UNAVAILABLE
    source: Optional[str] = None
    reconciliation: Optional[str] = None
    candidates: list[dict[str, Optional[str]]] = field(default_factory=list)
    notes: list[str] = field(default_factory=list)


@dataclass
class PageText:
    side: str
    lines: list[TextLine]


@dataclass
class SideReport:
    side: str
    quality: Quality
    boundary_found: bool
    rotation: int
    preprocessing_steps: list[str]
    line_count: int
    preprocess_ms: int
    ocr_ms: int


@dataclass
class AnalysisResult:
    schema_version: str
    catalogue_version: str
    document_type: Optional[str]
    classification_confidence: float
    recommended_action: str
    fields: list[FieldResult]
    primary_identifier_field: Optional[str]
    warnings: list[str]
    review_reasons: list[str]
    retry_reasons: list[str]
    sides: list[SideReport]
    timings: dict[str, int]
    thresholds: dict[str, float]
    engine: dict[str, str]
    is_mock: bool
    # Documents with a catalogue expiry rule only (driving licence): VALID | EXPIRED | UNRESOLVED and why.
    expiry: Optional[dict[str, str]] = None
    reject_reasons: list[str] = field(default_factory=list)
    registry_version: str = ""
    field_notes: list[str] = field(default_factory=list)  # optional-field uncertainty: recorded, never blocking
    pages: list[PageText] = field(default_factory=list)


def band_for(ocr: float, ext: float, cat: Catalogue) -> str:
    c = min(ocr, ext)
    return HIGH if c >= cat.high else MEDIUM if c >= cat.low else LOW


def _ocr_side(engine: OcrEngine, side: SideInput, hint: Optional[str], scenario: str,
              opts: PreprocessOptions, cat: Catalogue) -> tuple[OcrOutput, SideReport, tuple[int, int]]:
    pre = preprocess(side.raw, opts)
    img = pre.image
    out = engine.recognise(img, hint=hint, scenario=scenario, side=side.side)
    rotation = 0
    h, w = img.shape[:2]
    if not engine.is_mock and h > 1.1 * w:
        # Cards are landscape. A portrait crop is probably rotated: try 90 / 270 and keep the best classification.
        best = (classify([l.text for l in out.lines], cat).confidence, 0, out)
        for deg in (90, 270):
            o = engine.recognise(rotate(img, deg), hint=hint, scenario=scenario, side=side.side)
            c = classify([l.text for l in o.lines], cat).confidence
            if c > best[0]:
                best = (c, deg, o)
        _, rotation, out = best
    if rotation in (90, 270):
        h, w = w, h
    report = SideReport(side.side, pre.quality, pre.boundary_found, rotation, pre.steps + ([f"rotate_{rotation}"] if rotation else []),
                        len(out.lines), pre.duration_ms, out.duration_ms)
    return out, report, (w, h)


def _all_aliases(spec: DocumentSpec) -> list[str]:
    return [a for f in spec.fields for a in f.aliases]


def _validate(spec_field, cand: Optional[Candidate]) -> tuple[str, Optional[str]]:
    if cand is None:
        return MISSING, None
    if cand.validation is not None:
        return cand.validation
    v = VALIDATORS[spec_field.validator](cand.value)
    return v.status, v.code


def _expiry_step(spec: DocumentSpec, results: list[FieldResult], review: list[str], retry: list[str],
                 reject: list[str], warnings: list[str], today: date, time_zone: str) -> dict[str, str]:
    """Catalogue expiry rule (R1). Adds exactly one decision reason; never logs or returns the date."""
    rule = spec.expiry
    r = next(x for x in results if x.name == rule.field)
    iso = r.value if r.value and r.validation_status == VALID else None
    if iso is None and r.validation_status == UNCERTAIN and r.value and len(r.value) == 10 and r.value[4] == "-":
        iso = r.value  # an ambiguous reading that still names one real date (kept for the reviewer's comparison)
    decision = expiry_rules.decide(
        iso=iso, field_status=r.validation_status, field_code=r.validation_code, band=r.band,
        established_context=not any(c in review for c in _UNRELIABLE_CONTEXT), today=today, time_zone=time_zone)
    if decision.status == expiry_rules.EXPIRED:
        reject.append(expiry_rules.DOCUMENT_EXPIRED)
        warnings.append(expiry_rules.DOCUMENT_EXPIRED)
    elif decision.status == expiry_rules.UNRESOLVED:
        target = retry if decision.code in (expiry_rules.EXPIRY_NOT_READ, expiry_rules.EXPIRY_LOW_CONFIDENCE) else review
        if decision.code not in target:
            target.append(decision.code)
        if decision.code == expiry_rules.EXPIRY_UNCERTAIN and r.value and iso and iso < today.isoformat():
            warnings.append("EXPIRY_DATE_IN_PAST_UNCONFIRMED")
    return {"field": rule.field, "rule": decision.rule, "status": decision.status, "code": decision.code,
            "evaluatedOn": decision.evaluated_on, "timeZone": decision.time_zone}


def _field_status(cand: Optional[Candidate], validation: str, code: Optional[str], band: str) -> str:
    if cand is None or cand.value is None:
        return AMBIGUOUS if cand is not None and cand.reconciliation in (passport.CONFLICT, passport.UNRESOLVED) else UNAVAILABLE
    readable = validation == VALID or code == "DOCUMENT_EXPIRED"  # an expired date is still a clear reading
    return USABLE if readable and band == HIGH else AMBIGUOUS


def analyse(inputs: list[SideInput], engine: OcrEngine, cat: Catalogue, *, hint: Optional[str] = None,
            scenario: str = "AUTO", opts: PreprocessOptions = PreprocessOptions(), today: Optional[date] = None,
            time_zone: str = expiry_rules.DEFAULT_TIME_ZONE, include_text: bool = False) -> AnalysisResult:
    started = time.perf_counter()
    outputs: list[tuple[str, OcrOutput]] = []
    reports: list[SideReport] = []
    dims: list[tuple[int, int]] = []
    for side in inputs:
        out, rep, size = _ocr_side(engine, side, hint, scenario, opts, cat)
        outputs.append((side.side, out))
        reports.append(rep)
        dims.append(size)
    ocr_done = time.perf_counter()

    warnings: list[str] = []
    review: list[str] = []
    retry: list[str] = []
    for rep in reports:
        for issue in rep.quality.issues:
            code = f"IMAGE_{issue}"
            if code not in warnings:
                warnings.append(code)
            # Glare can erase part of a value while the visible remainder is still read with high confidence,
            # so values from a glare-affected image are never accepted without a reviewer.
            if issue == "GLARE" and code not in review:
                review.append(code)

    texts = [l.text for _, o in outputs for l in o.lines]
    engine_info = {"name": engine.name, "version": engine.version, "model": engine.model}
    thresholds = {"high": cat.high, "low": cat.low}

    reject: list[str] = []
    notes: list[str] = []
    pages: list[PageText] = []
    today = today or expiry_rules.today_in(time_zone)

    def finish(doc_type, conf, action, fields, primary, expiry=None) -> AnalysisResult:
        end = time.perf_counter()
        timings = {
            "preprocessMs": sum(r.preprocess_ms for r in reports),
            "ocrMs": sum(r.ocr_ms for r in reports),
            "extractionMs": int((end - ocr_done) * 1000),
            "totalMs": int((end - started) * 1000),
        }
        return AnalysisResult(SCHEMA_VERSION, cat.version, doc_type, conf, action, fields, primary, warnings, review,
                              retry, reports, timings, thresholds, engine_info, engine.is_mock, expiry, reject,
                              cat.registry_version, notes, pages)

    if not texts:
        retry.append("TEXT_NOT_FOUND")
        return finish(None, 0.0, RETRY, [], None)

    cls = classify(texts, cat, hint)
    if cls.document_type is None:
        warnings.append("UNSUPPORTED_DOCUMENT")
        retry.append("UNSUPPORTED_DOCUMENT")
        return finish(None, cls.confidence, RETRY, [], None)
    doc_type = cls.document_type
    if hint and hint != doc_type:
        warnings.append("DOCUMENT_TYPE_MISMATCH")
        review.append("DOCUMENT_TYPE_MISMATCH")
    if cls.confidence < 0.6:
        warnings.append("CLASSIFICATION_UNCERTAIN")
        review.append("CLASSIFICATION_UNCERTAIN")

    spec = cat.documents[doc_type]
    merged = Extraction()
    side_of: dict[str, str] = {}
    for side_name, out in outputs:  # front first; a field found on an earlier side wins
        side_lines = Lines(out.lines, _all_aliases(spec))
        if doc_type != "PASSPORT":
            ex = EXTRACTORS[doc_type](side_lines, spec)
        elif side_name == "FRONT":
            ex = passport.extract_data_page(out.lines, spec, today)
        else:
            ex = passport.extract_address_page(side_lines, spec)
        for name, cand in ex.fields.items():
            if name not in merged.fields:
                merged.fields[name] = cand
                side_of[name] = side_name
            elif (name == spec.primary_identifier and merged.fields[name].value and cand.value
                  and merged.fields[name].value[-4:] != cand.value[-4:]):
                merged.warn("IDENTIFIER_SIDE_MISMATCH", review=True)
        for w in ex.warnings:
            merged.warn(w, review=w in ex.review_reasons)
    for w in merged.warnings:
        if w not in warnings:
            warnings.append(w)
    for r in merged.review_reasons:
        if r not in review:
            review.append(r)

    groups_satisfied = {
        f.required_group for f in spec.fields
        if f.required_group and f.name in merged.fields and _validate(f, merged.fields[f.name])[0] in (VALID, UNCERTAIN)
    }
    human_review = spec.uncertainty_policy == "HUMAN_REVIEW"
    # Containment: what cannot be established from these images goes to a person. None of these claims anything was checked.
    back = next((out for s, out in outputs if s == "BACK"), None)
    held = []
    if doc_type == "PAN":
        held.append("PAN_STRUCTURE_NOT_ESTABLISHED")  # wording and a well-shaped number do not make a PAN card
    elif doc_type == "AADHAAR" and back is None:
        held.append("AADHAAR_BACK_NOT_PROVIDED")
    elif doc_type == "PASSPORT":
        if back is None:
            held.append("ADDRESS_PAGE_NOT_PROVIDED")
        elif not is_address_page([l.text for l in back.lines]):
            held.append("ADDRESS_PAGE_NOT_IDENTIFIED")
        else:  # nothing reliably ties an address page to this data page
            held.append("ADDRESS_PAGE_LINK_UNAVAILABLE")
    warnings.extend(r for r in held if r not in warnings)
    review.extend(r for r in held if r not in review)
    results: list[FieldResult] = []
    for f in spec.fields:
        cand = merged.fields.get(f.name)
        status, code = _validate(f, cand)
        required = f.required and not (f.required_group and f.required_group in groups_satisfied and cand is None)
        if cand is None and f.required_group and f.required_group in groups_satisfied:
            status = NOT_APPLICABLE
        ocr_c = round(cand.ocr, 3) if cand else 0.0
        ext_c = round(cand.ext, 3) if cand else 0.0
        band = band_for(ocr_c, ext_c, cat) if cand and cand.value is not None else LOW
        if status == UNCERTAIN and code == "DOCUMENT_EXPIRED":
            if "DOCUMENT_EXPIRED" not in warnings:
                warnings.append("DOCUMENT_EXPIRED")
            if "DOCUMENT_EXPIRED" not in review:
                review.append("DOCUMENT_EXPIRED")
        value = cand.value if cand else None
        candidates = list(cand.candidates) if cand else []
        if doc_type == "AADHAAR" and value and f.sensitivity != "PRIMARY_IDENTIFIER":
            value = mask_aadhaar_numbers(value)  # a number printed inside another field is masked as well
        state = _field_status(cand, status, code, band)
        source = None if value is None else cand.origin or ("DERIVED" if cand.source == "derived" else "OCR")
        results.append(FieldResult(f.name, f.label, value, ocr_c, ext_c, band, status, code, required, f.sensitivity,
                                   side_of.get(f.name), f.canonical_key, state, source,
                                   cand.reconciliation if cand else None, candidates, list(cand.notes) if cand else []))
        if not required:
            if state != USABLE and status != NOT_APPLICABLE and not f.derived and code != "DOCUMENT_EXPIRED":
                notes.append(f"{f.name.upper()}_{state}")
            continue
        unread = status == MISSING or value is None and state == UNAVAILABLE
        if unread or status in (INVALID_FORMAT, CHECKSUM_FAILED) or band == LOW:
            reason = f"{f.name.upper()}_{'NOT_READ' if unread else status if status != VALID else 'LOW_CONFIDENCE'}"
            if cand is not None and cand.reconciliation in (passport.CONFLICT, passport.UNRESOLVED):
                reason = f"{f.name.upper()}_VIZ_MRZ_{cand.reconciliation}"
            (review if human_review else retry).append(reason)
        elif band == MEDIUM or status == UNCERTAIN:
            if code == "DOCUMENT_EXPIRED":
                continue
            review.append(f"{f.name.upper()}_{'UNCERTAIN' if status == UNCERTAIN else 'MEDIUM_CONFIDENCE'}")

    for r in results:  # optional fields: expired validity still matters
        if not r.required and r.validation_code == "DOCUMENT_EXPIRED" and "DOCUMENT_EXPIRED" not in review:
            review.append("DOCUMENT_EXPIRED")
            if "DOCUMENT_EXPIRED" not in warnings:
                warnings.append("DOCUMENT_EXPIRED")

    expiry = None
    if spec.expiry is not None:
        expiry = _expiry_step(spec, results, review, retry, reject, warnings,
                              today, time_zone)

    if include_text and spec.full_text:
        identifiers = [v for r in results if "IDENTIFIER" in r.sensitivity
                       for v in [r.value, *(c["value"] for c in r.candidates)] if v]
        for (side_name, out), (w, h) in zip(outputs, dims):
            pages.append(PageText(side_name, build_lines(out.lines, w, h, aadhaar_page=doc_type == "AADHAAR",
                                                         known_identifiers=identifiers)))

    # An established expired document is rejected whatever else is wrong with the capture; otherwise recapture,
    # then review. An unresolved expiry always leaves a retry or review reason, so it can never PROCEED.
    action = REJECT if reject else RETRY if retry else MANUAL_REVIEW if review else PROCEED
    result = finish(doc_type, cls.confidence, action, results, spec.primary_identifier, expiry)
    # Metadata only: never values or recognised text.
    log.info("document analysed", extra={
        "processing_module": "ocr", "status": action, "duration_ms": result.timings["totalMs"],
        "document_type": doc_type, "field_count": sum(1 for r in results if r.value), "line_count": len(texts),
    })
    return result
