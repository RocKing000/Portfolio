"""Passport extraction on the live path: VIZ and MRZ are read independently and reconciled field by field.

Rules (owner requirements):
  * one usable source        -> accepted, recorded as single source;
  * both usable, equivalent  -> accepted, recorded as agreement (the printed form is kept);
  * both usable, different   -> no value; both readings preserved; a reviewer decides the case;
  * neither usable           -> unavailable.
No character is repaired, nothing is substituted from the other source silently, and a century is never chosen: an MRZ date
is compared on YYMMDD, and an MRZ-only date is usable only when exactly one century is plausible. Agreement between VIZ and
MRZ is a consistency signal only, not evidence that the passport is genuine.

The address page is a separate page with its own labels; it has no MRZ source.
"""
from __future__ import annotations

import re
from datetime import date
from typing import Optional

from modules.catalogue import DocumentSpec
from modules.document_validation.validators import MISSING, UNCERTAIN
from modules.field_extraction.extractors import ANCHORED, Candidate, Extraction, _address, _name
from modules.field_extraction.text import Lines
from modules.ocr.engines import OcrLine

from . import comparison as cmp
from . import mrz as mrzmod
from .mrz_source import MrzSource, extract_mrz
from .viz import DATE_FIELDS, NAME_FIELDS, READ, VIZ_FIELDS, extract_viz

USABLE, AMBIGUOUS, UNAVAILABLE = "USABLE", "AMBIGUOUS", "UNAVAILABLE"
AGREEMENT, CONFLICT, UNRESOLVED = "AGREEMENT", "CONFLICT", "UNRESOLVED"
SINGLE_VIZ, SINGLE_MRZ, NEITHER = "SINGLE_SOURCE_VIZ", "SINGLE_SOURCE_MRZ", "UNAVAILABLE"

# VIZ field -> the MRZ check digit that protects it (None: no check digit, only a strict parse is required).
_MRZ_FIELDS = {"passportNumber": "documentNumber", "surname": None, "givenNames": None, "nationality": None, "sex": None,
               "dateOfBirth": "birthDate", "dateOfExpiry": "expiryDate"}
_PREVIOUS_NUMBER_RE = re.compile(r"(?<![A-Z0-9])[A-Z][0-9]{7}(?![A-Z0-9])")
_ADDRESS_STOP_RE = re.compile(r"OLD\s*PASSPORT|FILE\s*(NO|NUMBER)|PASSPORT\s*NO", re.IGNORECASE)


def _iso(printed: str) -> str:
    m = re.fullmatch(r"(\d{2})/(\d{2})/(\d{4})", printed)
    if not m:
        return printed
    try:
        return date(int(m.group(3)), int(m.group(2)), int(m.group(1))).isoformat()
    except ValueError:
        return printed


def _mrz_reading(name: str, src: MrzSource) -> tuple[Optional[str], str, Optional[str]]:
    """-> (reading, status, note). ``status`` says whether the MRZ alone may supply the value."""
    r = src.result
    if not r.parsed:
        return None, UNAVAILABLE, "MRZ_NOT_READ"
    check = _MRZ_FIELDS[name]
    if name == "passportNumber":
        raw = r.document_number or None
    elif name in ("surname", "givenNames"):
        raw = (r.name.surname if name == "surname" else r.name.given_names) or None
    elif name == "nationality":
        raw = r.nationality or None
    elif name == "sex":
        raw = r.sex if r.sex != mrzmod.FILLER else None
    else:
        d = r.birth if name == "dateOfBirth" else r.expiry
        raw = (d.iso or d.raw) if d is not None else None
    if raw is None:
        return None, UNAVAILABLE, "MRZ_FIELD_EMPTY"
    if check is not None and not r.field_trusted(check):
        return raw, AMBIGUOUS, "MRZ_CHECK_DIGIT_NOT_VALID"
    if name in DATE_FIELDS:
        d = r.birth if name == "dateOfBirth" else r.expiry
        if d.iso is None:
            return raw, AMBIGUOUS, "MRZ_CENTURY_AMBIGUOUS" if d.ambiguous else "MRZ_DATE_NOT_RESOLVABLE"
    if name in NAME_FIELDS and r.name.maybe_truncated:
        return raw, AMBIGUOUS, "MRZ_NAME_MAY_BE_TRUNCATED"
    if name == "nationality":
        return ("INDIAN", USABLE, None) if raw == "IND" else (raw, AMBIGUOUS, "MRZ_NATIONALITY_UNRESOLVED")
    return raw, USABLE, None


def _reconcile(name: str, viz, src: MrzSource, comparison) -> Optional[Candidate]:
    """One field from its two independent readings; None when neither source produced anything."""
    viz_value = None if viz.value is None else (_iso(viz.value) if name in DATE_FIELDS else viz.value)
    viz_status = USABLE if viz.status == READ else AMBIGUOUS if viz.value is not None else UNAVAILABLE
    viz_score = viz.confidence or 0.0
    candidates, notes = [], []
    if viz_value is not None:
        candidates.append({"source": "VIZ", "value": viz_value, "status": viz_status})
    if name not in _MRZ_FIELDS:  # printed only
        if viz_value is None:
            return None
        validation = None if viz_status == USABLE else (UNCERTAIN, viz.code)
        return Candidate(viz_value, viz_score, ANCHORED, "label", validation, origin="VIZ", candidates=candidates)

    mrz_value, mrz_status, mrz_note = _mrz_reading(name, src)
    mrz_score = src.confidence or 0.0
    if mrz_value is not None:
        candidates.append({"source": "MRZ", "value": mrz_value, "status": mrz_status})
    if mrz_note and mrz_status != USABLE:
        notes.append(mrz_note)

    # Both read the field and the MRZ characters are internally consistent: compare (dates on YYMMDD only).
    comparable = viz_status == USABLE and comparison.status in (cmp.AGREE, cmp.AGREE_PREFIX, cmp.DISAGREE, cmp.UNRESOLVED_MAPPING)
    if comparable and mrz_value is not None:
        if comparison.agrees:
            if comparison.status == cmp.AGREE_PREFIX:
                notes.append("MRZ_NAME_MAY_BE_TRUNCATED")
            return Candidate(viz_value, max(viz_score, mrz_score), ANCHORED, "label", origin="VIZ_AND_MRZ",
                             reconciliation=AGREEMENT, candidates=candidates, notes=notes)
        outcome = CONFLICT if comparison.status == cmp.DISAGREE else UNRESOLVED
        return Candidate(None, min(viz_score, mrz_score), ANCHORED, "label", (UNCERTAIN, f"VIZ_MRZ_{outcome}"),
                         reconciliation=outcome, candidates=candidates, notes=notes)
    if viz_status == USABLE:
        return Candidate(viz_value, viz_score, ANCHORED, "label", origin="VIZ", reconciliation=SINGLE_VIZ,
                         candidates=candidates, notes=notes)
    if mrz_status == USABLE:
        if viz_status == AMBIGUOUS:
            notes.append("VIZ_AMBIGUOUS")
        return Candidate(mrz_value, mrz_score, ANCHORED, "mrz", origin="MRZ", reconciliation=SINGLE_MRZ,
                         candidates=candidates, notes=notes)
    if viz_status == AMBIGUOUS:
        return Candidate(viz_value, viz_score, ANCHORED, "label", (UNCERTAIN, viz.code), origin="VIZ",
                         reconciliation=NEITHER, candidates=candidates, notes=notes)
    if mrz_value is not None:  # read, but not usable: preserved as a candidate, never accepted
        return Candidate(None, mrz_score, ANCHORED, "mrz", (MISSING, mrz_note), reconciliation=NEITHER,
                         candidates=candidates, notes=notes)
    return None


def extract_data_page(raw_lines: list[OcrLine], spec: DocumentSpec, today: date) -> Extraction:
    ex = Extraction()
    aliases = {n: spec.field(n).aliases for n in VIZ_FIELDS}
    viz = extract_viz(raw_lines, aliases)
    src = extract_mrz(raw_lines, today)
    comparable = {n: viz.fields[n].value if viz.fields[n].status == READ else None for n in _MRZ_FIELDS}  # dates stay dd/mm/yyyy
    comparisons = cmp.compare(comparable, src.result)

    for name in VIZ_FIELDS:
        cand = _reconcile(name, viz.fields[name], src, comparisons.get(name))
        if cand is None:
            continue
        ex.fields[name] = cand
        if cand.reconciliation in (CONFLICT, UNRESOLVED):
            ex.warn("MRZ_VISUAL_MISMATCH", review=True)

    r = src.result
    score = src.confidence if src.confidence is not None else 1.0
    if not r.parsed:
        ex.put("mrzStatus", Candidate("NOT_READ", score, ANCHORED, "derived"))
        ex.warn("MRZ_NOT_READ", review=True)
    else:
        ok = r.all_checks_valid
        ex.put("mrzStatus", Candidate("CHECK_DIGITS_VALID" if ok else "CHECK_DIGITS_FAILED", score, ANCHORED, "derived"))
        if not ok:
            ex.warn("MRZ_CHECKSUM_FAILED", review=True)
        if r.issuing_state != "IND":
            ex.warn("MRZ_ISSUER_NOT_IND", review=True)
    if src.repair_proposed:
        ex.warn("MRZ_REPAIR_NOT_APPLIED")

    surname, given = ex.fields.get("surname"), ex.fields.get("givenNames")
    if surname and given and surname.value and given.value and surname.validation is None and given.validation is None:
        ex.put("name", Candidate(f"{given.value} {surname.value}", min(surname.ocr, given.ocr), min(surname.ext, given.ext),
                                 "derived"))
    return ex


def extract_address_page(lines: Lines, spec: DocumentSpec) -> Extraction:
    ex = Extraction()
    for name in ("fatherName", "motherName", "spouseName"):
        hit = lines.value_for(spec.field(name).aliases)
        value = _name(hit[0]) if hit else None
        if value:
            ex.put(name, Candidate(value, hit[1], ANCHORED, "label"))
    ex.put("address", _address(lines, spec, stop=lambda t: bool(_ADDRESS_STOP_RE.search(t)), max_lines=6))

    # The old-passport line often continues with a date and place: take only a number printed in the project shape.
    hit = lines.find_label(spec.field("previousPassportNumber").aliases)
    if hit is not None:
        for i in (hit.index, lines.below(hit.index)):
            if i is None:
                continue
            m = _PREVIOUS_NUMBER_RE.search(lines.lines[i].text.upper())
            if m:
                ex.put("previousPassportNumber", Candidate(m.group(0), lines.lines[i].score, ANCHORED, "label"))
                break
    hit = lines.value_for(spec.field("fileNumber").aliases)
    if hit:
        compact = re.sub(r"\s", "", hit[0]).upper()
        if re.search(r"[0-9]{4}", compact):
            ex.put("fileNumber", Candidate(compact[:24], hit[1], ANCHORED, "label"))
    return ex
