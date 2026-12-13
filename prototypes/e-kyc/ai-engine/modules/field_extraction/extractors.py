"""Document-specific field extractors.

Each extractor receives the OCR lines of one image and returns located candidate values. Labels/aliases come
from the catalogue; extraction relies on labels and patterns rather than fixed coordinates.

extractionConfidence weights (rule weights, not probabilities):
  1.00  ANCHORED    value next to its label, or a self-checking value (MRZ field with a valid check digit)
  0.90  PATTERN     a strict, self-identifying pattern (e.g. the PAN shape) found without a label
  0.85  RELATIVE    located by its position relative to an anchored field (e.g. the name line above DOB)
  0.60  POSITIONAL  a positional guess with no anchor
  0.00  not found
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from typing import Callable, Optional

from modules.catalogue import DocumentSpec
from modules.document_validation.expiry import read_validity_date
from modules.document_validation.validators import parse_td3, validate_aadhaar
from modules.field_extraction.text import (
    Lines,
    clean_name,
    find_all_dates,
    find_date,
    fix_by_shape,
    looks_like_name,
    normalise_gender,
)

ANCHORED, PATTERN, RELATIVE, POSITIONAL = 1.0, 0.9, 0.85, 0.6

HEADER_WORDS = ("GOVERNMENT", "GOVT", "INDIA", "INCOME TAX", "DEPARTMENT", "AUTHORITY", "COMMISSION", "ELECTION", "REPUBLIC",
                "PASSPORT", "LICENCE", "LICENSE", "CARD", "PERMANENT", "ACCOUNT", "AADHAAR", "IDENTITY", "ELECTOR",
                "TRANSPORT", "UNION", "SIGNATURE", "MALE", "FEMALE", "ADDRESS", "DOB", "BIRTH", "PEHCHAN",
                # printed overlays that are never part of a name (specimen / sample marks, security text)
                "SPECIMEN", "SYNTHETIC", "VALID DOCUMENT", "SAMPLE DOCUMENT")

# Text that ends an address block: marks and labels of other fields that follow the address on some layouts.
NOT_ADDRESS_RE = re.compile(r"SPECIMEN|SYNTHETIC|HELPLINE|FIRST ISSUE|ISSUE DATE|HOLDER.?S SIGNATURE|FACSIMILE", re.IGNORECASE)


@dataclass
class Candidate:
    value: Optional[str]  # None only where sources conflict or none is usable (passport VIZ/MRZ)
    ocr: float
    ext: float
    source: str
    # Validation computed during extraction, for values whose checked form is not kept (full Aadhaar number).
    validation: Optional[tuple[str, Optional[str]]] = None
    # Provenance, set where more than one source is considered: VIZ | MRZ | VIZ_AND_MRZ, the reconciliation outcome and
    # every source reading (kept even when no value is accepted).
    origin: Optional[str] = None
    reconciliation: Optional[str] = None
    candidates: list[dict[str, Optional[str]]] = field(default_factory=list)
    notes: list[str] = field(default_factory=list)


@dataclass
class Extraction:
    fields: dict[str, Candidate] = field(default_factory=dict)
    warnings: list[str] = field(default_factory=list)
    review_reasons: list[str] = field(default_factory=list)

    def put(self, name: str, cand: Optional[Candidate]) -> None:
        if cand is not None and cand.value and name not in self.fields:
            self.fields[name] = cand

    def warn(self, code: str, review: bool = False) -> None:
        if code not in self.warnings:
            self.warnings.append(code)
        if review and code not in self.review_reasons:
            self.review_reasons.append(code)


def _aliases(spec: DocumentSpec, name: str) -> tuple[str, ...]:
    return spec.field(name).aliases


def _labelled_text(lines: Lines, spec: DocumentSpec, name: str, transform: Callable[[str], Optional[str]]) -> Optional[Candidate]:
    hit = lines.value_for(_aliases(spec, name))
    if hit is None:
        return None
    value = transform(hit[0])
    return Candidate(value, hit[1], ANCHORED, "label") if value else None


def _name(text: str) -> Optional[str]:
    n = clean_name(text)
    return n if len(n.replace(" ", "")) >= 2 else None


def _place(text: str) -> Optional[str]:
    """A place name: at least three letters (a two-letter fragment is a stray overlay or a cut-off read, not a place)."""
    t = _text(text)
    return t if t and len(re.sub(r"[^A-Za-z]", "", t)) >= 3 else None


_RELATION_RE = re.compile(r"^\s*(S|D|W|C)\s*/\s*O", re.IGNORECASE)


def _is_address_like(text: str) -> bool:
    """A line that belongs to an address or a relation line, never to the holder's name."""
    # Names contain no digits; a digit in a line above the date of birth means house number / PIN, so skip it (a name the
    # recogniser garbled with a digit is then skipped too, which fails safe: the name is reported as not read).
    return bool(re.search(r"[0-9]", text) or _RELATION_RE.match(text))


def _date(text: str) -> Optional[str]:
    return find_date(text)


def _validity_date(lines: Lines, spec: DocumentSpec, name: str) -> Optional[Candidate]:
    """Expiry date read strictly (rule R1): a single clean dd/mm/yyyy date is VALID; several dates, a two-digit year
    or repaired characters are UNCERTAIN (ambiguous), an impossible date is UNCERTAIN (invalid); label text with no
    date-like content counts as not read."""
    hit = lines.value_for(_aliases(spec, name))
    if hit is None:
        return None
    reading = read_validity_date(hit[0])
    if reading.status == "MISSING":
        return None
    value = reading.iso or reading.display
    validation = None if reading.status == "VALID" else (reading.status, reading.code)
    return Candidate(value, hit[1], ANCHORED, "label", validation)


def _text(text: str) -> Optional[str]:
    t = re.sub(r"\s+", " ", text).strip(" :,.")
    return t.upper() if t else None


def _address(lines: Lines, spec: DocumentSpec, stop: Callable[[str], bool], max_lines: int = 4) -> Optional[Candidate]:
    """Address after its label: the rest of the label line and/or the following lines, until ``stop``."""
    hit = lines.find_label(_aliases(spec, "address"))
    if hit is None:
        return None
    parts: list[str] = []
    score = 1.0
    if re.search(r"[A-Za-z0-9]", hit.remainder):
        parts.append(hit.remainder)
        score = lines.lines[hit.index].score
    label = lines.lines[hit.index]
    for j in range(hit.index + 1, min(len(lines), hit.index + 1 + max_lines)):
        t = lines.lines[j].text
        if stop(t) or NOT_ADDRESS_RE.search(t) or lines.is_label(j):
            break
        if lines.lines[j].x0 < label.x0 - 3 * max(label.height, 1.0):
            continue  # far left of the address block (QR / photo region noise, overlay fragments): not part of it
        parts.append(t.strip())
        score = min(score, lines.lines[j].score)
    value = _text(" ".join(parts)) if parts else None
    return Candidate(value, score, ANCHORED, "label") if value else None


def _find_token(lines: Lines, shape: str) -> Optional[tuple[str, float, int]]:
    """Find a token of ``shape`` (A=letter, 9=digit) in any line. Exact matches win over OCR-repaired ones.

    Adjacent tokens are also tried joined, for values the recogniser split with a space."""
    n = len(shape)
    found: list[tuple[int, str, float, int]] = []
    for i, ln in enumerate(lines.lines):
        toks = re.findall(r"[A-Za-z0-9|]+", ln.text)
        for t in toks + [a + b for a, b in zip(toks, toks[1:])]:
            if len(t) != n:
                continue
            fixed = fix_by_shape(t, shape)
            if fixed:
                found.append((0 if fixed == t else 1, fixed, ln.score, i))
    if not found:
        return None
    _, value, score, i = min(found, key=lambda f: (f[0], f[3]))
    return value, score, i


# Aadhaar
AADHAAR_MASKED_RE = re.compile(r"(?<![A-Za-z0-9])[Xx×*]{4}\s?[Xx×*]{4}\s?([0-9OIlSB]{4})(?![0-9])")
AADHAAR_FULL_RE = re.compile(r"(?<![0-9])([2-9][0-9]{3})\s?([0-9]{4})\s?([0-9]{4})(?![0-9])")
VID_RE = re.compile(r"(?<![0-9])[0-9]{4}\s?[0-9]{4}\s?[0-9]{4}\s?[0-9]{4}(?![0-9])")


def extract_aadhaar(lines: Lines, spec: DocumentSpec) -> Extraction:
    ex = Extraction()
    for i, ln in enumerate(lines.lines):
        text = ln.text
        if VID_RE.search(text) or re.search(r"\bVID\b", text, re.IGNORECASE):
            ex.warn("VID_IGNORED")
            continue  # a Virtual ID is never treated as an Aadhaar number
        m = AADHAAR_MASKED_RE.search(text)
        if m:
            last4 = m.group(1).translate(str.maketrans("OIlSB", "01158"))
            ex.put("aadhaarNumber", Candidate("XXXXXXXX" + last4, ln.score, PATTERN, "pattern"))
            ex.put("aadhaarFormat", Candidate("MASKED", ln.score, PATTERN, "derived"))
            continue
        m = AADHAAR_FULL_RE.search(text)
        if m and "aadhaarNumber" not in ex.fields:
            # The full number exists only inside this block: it is format/checksum-checked and then replaced
            # by its last 4 digits. It is never stored, logged or returned.
            full = "".join(m.groups())
            check = validate_aadhaar(full)
            ex.put("aadhaarNumber", Candidate("XXXXXXXX" + full[-4:], ln.score, PATTERN, "pattern",
                                              validation=(check.status, check.code)))
            del full
            ex.put("aadhaarFormat", Candidate("FULL_NUMBER_VISIBLE", ln.score, PATTERN, "derived"))
            ex.warn("FULL_AADHAAR_VISIBLE", review=True)

    dob_hit = lines.find_label(_aliases(spec, "dateOfBirth"))
    yob_hit = lines.find_label(_aliases(spec, "yearOfBirth"))
    anchor = None
    if dob_hit:
        value = find_date(dob_hit.remainder) or (find_date(lines.lines[j].text) if (j := lines.below(dob_hit.index)) is not None else None)
        if value:
            ex.put("dateOfBirth", Candidate(value, lines.lines[dob_hit.index].score, ANCHORED, "label"))
            anchor = dob_hit.index
    if yob_hit and "dateOfBirth" not in ex.fields:
        m = re.search(r"(19|20)[0-9]{2}", yob_hit.remainder)
        if m:
            ex.put("yearOfBirth", Candidate(m.group(0), lines.lines[yob_hit.index].score, ANCHORED, "label"))
            anchor = yob_hit.index
    for ln in lines.lines:
        g = normalise_gender(ln.text)
        if g:
            ex.put("gender", Candidate(g, ln.score, PATTERN, "pattern"))
            break
    if anchor is not None:  # the name is printed directly above the date / year of birth
        for j in range(anchor - 1, max(-1, anchor - 7), -1):
            if _is_address_like(lines.lines[j].text):
                continue  # address / PIN / "S/O" lines sit between the name and the date of birth on some layouts
            cand = clean_name(lines.lines[j].text)
            if looks_like_name(cand, HEADER_WORDS):
                ex.put("name", Candidate(cand, lines.lines[j].score, RELATIVE, "relative"))
                break
    ex.put("address", _address(lines, spec, stop=lambda t: bool(AADHAAR_MASKED_RE.search(t) or AADHAAR_FULL_RE.search(t)
                                                            or VID_RE.search(t))))
    return ex


# PAN
def extract_pan(lines: Lines, spec: DocumentSpec) -> Extraction:
    ex = Extraction()
    tok = _find_token(lines, "AAAAA9999A")
    if tok:
        ex.put("panNumber", Candidate(tok[0], tok[1], PATTERN, "pattern"))
    ex.put("name", _labelled_text(lines, spec, "name", _name))
    ex.put("fatherName", _labelled_text(lines, spec, "fatherName", _name))
    ex.put("dateOfBirth", _labelled_text(lines, spec, "dateOfBirth", _date))
    if "name" not in ex.fields:
        # Older PAN layout has no labels: name, father's name, date of birth in that order under the header.
        names = [(clean_name(l.text), l.score) for k, l in enumerate(lines.lines)
                 if looks_like_name(clean_name(l.text), HEADER_WORDS) and not re.search(r"[0-9]", l.text)
                 and not lines.is_label(k)]  # "Name" itself is never a name
        if names:
            ex.put("name", Candidate(names[0][0], names[0][1], POSITIONAL, "position"))
        if len(names) > 1:
            ex.put("fatherName", Candidate(names[1][0], names[1][1], POSITIONAL, "position"))
    if "dateOfBirth" not in ex.fields:
        dates = [(d, l.score) for l in lines.lines for d in find_all_dates(l.text)]
        if len(dates) == 1:
            ex.put("dateOfBirth", Candidate(dates[0][0], dates[0][1], PATTERN, "pattern"))
    return ex


# passport
def _mrz_lines(lines: Lines) -> Optional[tuple[str, str, float]]:
    cands = []
    for ln in lines.lines:
        t = re.sub(r"\s+", "", ln.text.upper()).replace("«", "<").replace("‹", "<").replace("く", "<")
        if len(t) >= 30 and t.count("<") >= 2 and re.fullmatch(r"[A-Z0-9<]+", t):
            cands.append((t, ln.score))
    for k in range(len(cands) - 1):
        l1, l2 = cands[k][0], cands[k + 1][0]
        if not l1.startswith("P"):
            continue
        l1 = (l1 + "<" * 44)[:44] if len(l1) <= 44 else l1[:44]
        if len(l2) == 45 and l2.endswith("<"):
            l2 = l2[:44]
        if len(l2) != 44:
            continue
        # digits are expected at fixed positions of line 2
        l2 = l2[:9] + l2[9].translate(TO_D) + l2[10:13] + l2[13:20].translate(TO_D) + l2[20] + l2[21:28].translate(TO_D) + l2[28:]
        return l1, l2, min(cands[k][1], cands[k + 1][1])
    return None


TO_D = str.maketrans({"O": "0", "I": "1", "L": "1", "S": "5", "B": "8", "Z": "2", "G": "6", "D": "0", "Q": "0"})


def extract_passport(lines: Lines, spec: DocumentSpec) -> Extraction:
    """LEGACY, not on the live path (replaced by modules/passport/runtime.py): it fills unread printed values from the MRZ
    and repairs MRZ digits. Kept only because the passport evaluation harness contrasts against it."""
    ex = Extraction()
    hit = lines.value_for(_aliases(spec, "passportNumber"))
    if hit:
        fixed = fix_by_shape(re.sub(r"\s", "", hit[0])[:8], "A9999999")
        if fixed:
            ex.put("passportNumber", Candidate(fixed, hit[1], ANCHORED, "label"))
    ex.put("surname", _labelled_text(lines, spec, "surname", _name))
    ex.put("givenNames", _labelled_text(lines, spec, "givenNames", _name))
    ex.put("nationality", _labelled_text(lines, spec, "nationality", _text))
    sex = lines.value_for(_aliases(spec, "sex"))
    if sex and re.fullmatch(r"\s*[MFX]\s*", sex[0].upper()):
        ex.put("sex", Candidate(sex[0].strip().upper(), sex[1], ANCHORED, "label"))
    for f in ("dateOfBirth", "dateOfIssue", "dateOfExpiry"):
        ex.put(f, _labelled_text(lines, spec, f, _date))
    ex.put("placeOfBirth", _labelled_text(lines, spec, "placeOfBirth", _place))
    ex.put("placeOfIssue", _labelled_text(lines, spec, "placeOfIssue", _place))

    mrz = _mrz_lines(lines)
    if mrz is None:
        ex.put("mrzStatus", Candidate("NOT_READ", 1.0, ANCHORED, "derived"))
        ex.warn("MRZ_NOT_READ")
    else:
        td3 = parse_td3(mrz[0], mrz[1])
        if td3 is None:
            ex.put("mrzStatus", Candidate("NOT_READ", mrz[2], ANCHORED, "derived"))
            ex.warn("MRZ_NOT_READ")
        else:
            ok = td3.all_checks_valid
            ex.put("mrzStatus", Candidate("CHECK_DIGITS_VALID" if ok else "CHECK_DIGITS_FAILED", mrz[2], ANCHORED, "mrz"))
            if not ok:
                ex.warn("MRZ_CHECKSUM_FAILED", review=True)
            w = ANCHORED if ok else POSITIONAL
            mrz_values = {"passportNumber": td3.document_number if td3.checks["documentNumber"] else None,
                          "surname": td3.surname or None, "givenNames": td3.given_names or None,
                          "dateOfBirth": td3.birth_date if td3.checks["birthDate"] else None,
                          "dateOfExpiry": td3.expiry_date if td3.checks["expiryDate"] else None,
                          "sex": td3.sex if td3.sex in "MFX" else None,
                          "nationality": "INDIAN" if td3.nationality == "IND" else None}
            for name, mv in mrz_values.items():
                if not mv:
                    continue
                visual = ex.fields.get(name)
                if visual is None:
                    ex.put(name, Candidate(mv, mrz[2], w, "mrz"))
                elif _norm(visual.value) != _norm(mv) and not (name == "nationality"):
                    ex.warn("MRZ_VISUAL_MISMATCH", review=True)
            if td3.issuing_state != "IND":
                ex.warn("MRZ_ISSUER_NOT_IND", review=True)
    if "surname" in ex.fields and "givenNames" in ex.fields:
        s, g = ex.fields["surname"], ex.fields["givenNames"]
        ex.put("name", Candidate(f"{g.value} {s.value}", min(s.ocr, g.ocr), min(s.ext, g.ext), "derived"))
    return ex


def _norm(v: str) -> str:
    return re.sub(r"[^A-Z0-9]", "", v.upper())


# driving licence
def extract_driving_licence(lines: Lines, spec: DocumentSpec) -> Extraction:
    ex = Extraction()
    hit = lines.value_for(_aliases(spec, "licenceNumber"))
    if hit:
        compact = re.sub(r"[\s\-/]", "", hit[0]).upper()
        # A 16th digit means the line ran into something else: cutting it to 15 would invent a plausible number, and
        # keeping it would hide a clean reading from the other side. This side then gives no number.
        if len(compact) <= 15 or not compact[15].isdigit():
            fixed = fix_by_shape(compact[:15], "AA9999999999999") if len(compact) >= 15 else None
            ex.put("licenceNumber", Candidate(fixed or compact[:20], hit[1], ANCHORED, "label"))
    if "licenceNumber" not in ex.fields:
        for ln in lines.lines:
            m = re.search(r"\b([A-Z]{2})[ -]?([0-9OIlSB]{2})[ -]?((?:19|20)[0-9OIlSB]{2})[ -]?([0-9OIlSB]{7})\b", ln.text.upper())
            if m:
                fixed = fix_by_shape("".join(m.groups()), "AA9999999999999")
                if fixed:
                    ex.put("licenceNumber", Candidate(fixed, ln.score, PATTERN, "pattern"))
                    break
    ex.put("name", _labelled_text(lines, spec, "name", _name))
    ex.put("relativeName", _labelled_text(lines, spec, "relativeName", _name))
    for f in ("dateOfBirth", "dateOfIssue"):
        ex.put(f, _labelled_text(lines, spec, f, _date))
    ex.put("validTill", _validity_date(lines, spec, "validTill"))
    ex.put("issuingAuthority", _labelled_text(lines, spec, "issuingAuthority", _text))
    classes = []
    for ln in lines.lines:
        for tok in re.findall(r"\b(LMV-NT|LMV-TR|LMV|MCWG|MCWOG|HMV|HGMV|HPMV|TRANS|TRV|MGV|INVCRG|E-RIKSHAW)\b", ln.text.upper()):
            if tok not in classes:
                classes.append(tok)
    if classes:
        ex.put("vehicleClasses", Candidate(" ".join(classes), 1.0, PATTERN, "pattern"))
    ex.put("address", _address(lines, spec, stop=lambda t: bool(re.search(r"COV|AUTHORITY|:", t, re.IGNORECASE))))
    return ex


# voter ID
def extract_voter_id(lines: Lines, spec: DocumentSpec) -> Extraction:
    ex = Extraction()
    hit = lines.value_for(_aliases(spec, "epicNumber"))
    if hit:
        compact = re.sub(r"\s", "", hit[0]).upper()
        ex.put("epicNumber", Candidate(fix_by_shape(compact[:10], "AAA9999999") or compact[:24], hit[1], ANCHORED, "label"))
    if "epicNumber" not in ex.fields:
        tok = _find_token(lines, "AAA9999999")
        if tok:
            ex.put("epicNumber", Candidate(tok[0], tok[1], PATTERN, "pattern"))
    ex.put("name", _labelled_text(lines, spec, "name", _name))
    ex.put("relativeName", _labelled_text(lines, spec, "relativeName", _name))
    g = lines.value_for(_aliases(spec, "gender"))
    if g and normalise_gender(g[0]):
        ex.put("gender", Candidate(normalise_gender(g[0]), g[1], ANCHORED, "label"))
    ex.put("dateOfBirth", _labelled_text(lines, spec, "dateOfBirth", _date))
    ex.put("address", _address(lines, spec, stop=lambda t: bool(re.search(r"OFFICER|DATE|:", t, re.IGNORECASE))))
    return ex


EXTRACTORS: dict[str, Callable[[Lines, DocumentSpec], Extraction]] = {
    "AADHAAR": extract_aadhaar,
    "PAN": extract_pan,
    "DRIVING_LICENSE": extract_driving_licence,
    "VOTER_ID": extract_voter_id,
}
