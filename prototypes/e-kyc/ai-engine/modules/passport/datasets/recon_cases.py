"""Paired VIZ/MRZ scenarios for Phase 4.3 (independent extraction and reconciliation).

Independence.  Every expected result is DECLARED here, per scenario, from what the scenario does to a fictitious source record
(e.g. "the VIZ number is changed and the MRZ is not -> that field must be MISMATCH").  Nothing is computed by running `viz.py`,
`mrz_source.py` or `reconciliation.py`.  MRZ lines come from the Phase 4.2 oracle (`td3_cases.build`, which uses its own check-digit
implementation); a scenario that wants an MRZ with a failing check digit alters characters AFTER building and does not recompute.

Evidence tier.  These are deterministic text-level fixtures (a synthetic page is described as OCR lines placed per one of the three
project-drawn mock templates).  They are NOT Indian passport layouts, and every identity and number is fictitious.  The same scenario
table feeds the rendered mock pages in `recon_build.py` (Tier B), so a page can be compared with the text-level expectation.
"""
from __future__ import annotations

import json
from dataclasses import dataclass, replace
from typing import Any, Callable, Optional

from modules.ocr.engines import OcrLine

from . import images as img, td3_cases as td

FIXTURE = td.FIXTURE_DIR / "reconciliation_cases.json"
REQUIRED = ("passportNumber", "surname", "givenNames", "dateOfBirth", "dateOfExpiry", "sex", "nationality")
VIZ_ONLY = ("placeOfBirth", "dateOfIssue", "placeOfIssue")
RELATION_FOR_TEMPLATE = {"MOCK_A": "SYNTHETIC_VALUE_RIGHT_OF_LABEL", "MOCK_B": "SYNTHETIC_VALUE_BELOW_LABEL", "MOCK_C": "SYNTHETIC_VALUE_LEFT_OF_LABEL"}
# person (td3_cases) -> (template, split): one person per split, so leakage control is by person and by template at once
TEXT_PERSONS = {0: "MOCK_A", 8: "MOCK_B", 10: "MOCK_C"}


@dataclass(frozen=True)
class Rec:
    surname: str
    given: str
    number: str
    dob: str          # YYMMDD
    sex: str
    exp: str          # YYMMDD
    birth_century: str = "19"


def rec_for_person(p: int) -> Rec:
    s, g, n, d, x, e = td.PERSONS[p]
    return Rec(s, g, n, d, x, e, "20" if p == 4 else "19")


def _ddmmyyyy(yymmdd: str, century: str) -> str:
    return f"{yymmdd[4:]}/{yymmdd[2:4]}/{century}{yymmdd[:2]}"


def printed(rec: Rec) -> dict[str, Optional[str]]:
    return {"passportNumber": rec.number, "surname": rec.surname, "givenNames": rec.given, "nationality": "INDIAN", "sex": rec.sex,
            "dateOfBirth": _ddmmyyyy(rec.dob, rec.birth_century), "placeOfBirth": "TESTVILLE", "dateOfIssue": "01/08/2021",
            "placeOfIssue": "TESTCITY", "dateOfExpiry": _ddmmyyyy(rec.exp, "20")}


def mrz_for(rec: Rec, **kw) -> tuple[str, str]:
    a = dict(surname=rec.surname, given=rec.given, number=rec.number, dob=rec.dob, sex=rec.sex, exp=rec.exp)
    a.update(kw)
    return td.build(0, **a)


# small mutators
def other_digit(number: str, by: int = 1) -> str:
    return number[:-1] + str((int(number[-1]) + by) % 10)


def other_day(yymmdd: str) -> str:
    d = int(yymmdd[4:])
    return yymmdd[:4] + f"{(d % 27) + 1:02d}"          # always 1..27, so it stays a real date in every month


def other_name(n: str) -> str:
    return "QQ" + n[2:] if n[:2] != "QQ" else "ZZ" + n[2:]


# scenario table
@dataclass
class Scn:
    id: str
    family: str
    desc: str
    rec: dict = None                                   # overrides to the person's record
    viz: Optional[Callable[[dict, Rec], None]] = None  # mutates the printed values
    mrz: Optional[Callable[[Rec], tuple[str, str]]] = None   # builds the MRZ (default: valid MRZ of the record)
    no_mrz: bool = False
    technical: Optional[str] = None
    outcomes: dict = None                              # field -> expected outcome (default MATCH for required, NO_MRZ_COUNTERPART for printed-only)
    recon: str = "RECONCILIATION_CONSISTENT"
    viz_status: dict = None
    reasons: tuple = ()                                # reason codes that must appear in the page-level reasons
    qualifiers: dict = None
    viz_value_none: tuple = ()                         # fields whose VIZ value must be None (never filled from the MRZ)
    mrz_value_none: tuple = ()
    contradiction: tuple = ()                          # fields where the two representations differ BY CONSTRUCTION: never MATCH


def _setv(**kw):
    def f(v, rec):
        for k, val in kw.items():
            v[k] = val(rec) if callable(val) else val
    return f


def _post(fn):
    """MRZ = valid MRZ of the record with a post-build character change (check digits are NOT recomputed)."""
    return lambda rec: fn(*mrz_for(rec))


M, X, A, U, V, B, MR, N = "MATCH", "MISMATCH", "AMBIGUOUS_VALUE", "UNRESOLVED_MAPPING", "VIZ_UNAVAILABLE", "BOTH_UNAVAILABLE", "MRZ_UNAVAILABLE", "NO_MRZ_COUNTERPART"
CONS, REV, INC, ERR = "RECONCILIATION_CONSISTENT", "RECONCILIATION_REVIEW_REQUIRED", "RECONCILIATION_INCOMPLETE", "RECONCILIATION_ERROR"


def scenarios() -> list[Scn]:
    s: list[Scn] = []
    add = lambda *a, **k: s.append(Scn(*a, **k))  # noqa: E731

    # A. consistent
    add("consistent", "consistent", "VIZ and MRZ agree on every cross-checked field", viz_value_none=())
    add("consistent-name-conventions", "consistent", "apostrophe and hyphen in the printed surname follow the ICAO name conventions in the MRZ",
        rec=dict(surname="DSOUZA ROY"), viz=_setv(surname="D'SOUZA-ROY"))
    add("consistent-name-truncation", "consistent", "MRZ given names truncated at 39 characters, printed names complete",
        rec=dict(surname="LONGSURNAMEFORTRUNCATION", given="FIRSTNAMEALPHA SECONDGIVEN"),
        qualifiers={"givenNames": "MRZ_MAY_BE_TRUNCATED"})

    # B. VIZ altered, MRZ unchanged
    for fld, label, fn in (("passportNumber", "number", lambda r: other_digit(r.number)),
                           ("surname", "surname", lambda r: other_name(r.surname)),
                           ("givenNames", "given names", lambda r: other_name(r.given)),
                           ("dateOfBirth", "date of birth", lambda r: _ddmmyyyy(other_day(r.dob), r.birth_century)),
                           ("dateOfExpiry", "date of expiry", lambda r: _ddmmyyyy(other_day(r.exp), "20")),
                           ("sex", "sex", lambda r: "M" if r.sex == "F" else "F")):
        add(f"viz-altered-{fld}", "viz-altered", f"printed {label} differs, MRZ unchanged", viz=_setv(**{fld: fn}),
            outcomes={fld: X}, recon=REV, contradiction=(fld,), reasons=(f"MISMATCH:{fld}",))

    # C. MRZ altered, VIZ unchanged (check digits recomputed: a well-formed MRZ that disagrees)
    for fld, label, kw in (("passportNumber", "number", lambda r: dict(number=other_digit(r.number))),
                           ("surname", "surname", lambda r: dict(surname=other_name(r.surname))),
                           ("givenNames", "given names", lambda r: dict(given=other_name(r.given))),
                           ("dateOfBirth", "date of birth", lambda r: dict(dob=other_day(r.dob))),
                           ("dateOfExpiry", "date of expiry", lambda r: dict(exp=other_day(r.exp))),
                           ("sex", "sex", lambda r: dict(sex="M" if r.sex == "F" else "F"))):
        add(f"mrz-altered-{fld}", "mrz-altered", f"MRZ {label} differs (check digits recomputed), VIZ unchanged",
            mrz=(lambda kw: lambda r: mrz_for(r, **kw(r)))(kw), outcomes={fld: X}, recon=REV, contradiction=(fld,), reasons=(f"MISMATCH:{fld}",))
    # C2. MRZ altered WITHOUT recomputing the check digit: the MRZ is internally inconsistent
    add("mrz-altered-number-checkdigit-failed", "mrz-altered", "one MRZ number digit changed, check digits not recomputed",
        mrz=_post(lambda l1, l2: (l1, td.bump(l2, 8))), outcomes={"passportNumber": A}, recon=REV, contradiction=("passportNumber",),
        reasons=("AMBIGUOUS_VALUE:passportNumber", "MRZ_CHECK_INVALID:documentNumber", "MRZ_CHECK_INVALID:composite"))
    add("mrz-altered-dob-checkdigit-failed", "mrz-altered", "one MRZ birth-date digit changed, check digits not recomputed",
        mrz=_post(lambda l1, l2: (l1, td.bump(l2, 19))), outcomes={"dateOfBirth": A}, recon=REV, contradiction=("dateOfBirth",),
        reasons=("AMBIGUOUS_VALUE:dateOfBirth", "MRZ_CHECK_INVALID:birthDate"))

    # D. both altered
    add("both-altered-same-number", "both-altered", "VIZ and MRZ carry the SAME (different from the issued) number: reconciliation cannot see this; agreement is not authenticity",
        rec=dict(number="Z3000700"), recon=CONS)       # MATCH by construction: documented limitation, asserted so nobody mistakes MATCH for 'genuine'
    add("both-altered-different-number", "both-altered", "VIZ and MRZ carry two different numbers, neither the issued one",
        rec=dict(number="Z3000700"), viz=_setv(passportNumber="Z3000701"), mrz=lambda r: mrz_for(r, number="Z3000702"),
        outcomes={"passportNumber": X}, recon=REV, contradiction=("passportNumber",), reasons=("MISMATCH:passportNumber",))

    # E. ambiguous / unreadable / missing
    add("ambiguous-viz-letter-O-for-zero-number", "ambiguous", "printed number reads with letter O where the MRZ has zeros", rec=dict(number="Z3000700"),
        viz=_setv(passportNumber="Z3OOO7OO"), outcomes={"passportNumber": A}, recon=REV, viz_status={"passportNumber": "AMBIGUOUS"}, reasons=("AMBIGUOUS_VALUE:passportNumber",))
    add("ambiguous-viz-letter-I-for-one-number", "ambiguous", "printed number reads with letter I where the MRZ has ones", rec=dict(number="Z3100101"),
        viz=_setv(passportNumber="Z3I00I0I"), outcomes={"passportNumber": A}, recon=REV, viz_status={"passportNumber": "AMBIGUOUS"}, reasons=("AMBIGUOUS_VALUE:passportNumber",))
    add("confusable-does-not-hide-a-real-difference", "ambiguous", "printed number has letter O AND a different digit than the MRZ: no reading agrees", rec=dict(number="Z3000700"),
        viz=_setv(passportNumber="Z3OOO7O1"), outcomes={"passportNumber": X}, recon=REV, viz_status={"passportNumber": "AMBIGUOUS"}, contradiction=("passportNumber",),
        reasons=("MISMATCH:passportNumber",))
    add("ambiguous-viz-letter-O-for-zero-date", "ambiguous", "printed date of birth reads with letter O", rec=dict(dob="880314"),
        viz=_setv(dateOfBirth="14/O3/1988"), outcomes={"dateOfBirth": A}, recon=REV, viz_status={"dateOfBirth": "AMBIGUOUS"})
    add("ambiguous-mrz-letter-O-in-number", "ambiguous", "MRZ number holds letter O where the check digit expects zero (not recomputed)", rec=dict(number="Z3000700"),
        mrz=_post(lambda l1, l2: (l1, td.tamper(l2, 3, "O"))), outcomes={"passportNumber": A}, recon=REV, reasons=("AMBIGUOUS_VALUE:passportNumber", "MRZ_CHECK_INVALID:documentNumber"))
    add("ambiguous-mrz-letter-O-in-dob", "ambiguous", "MRZ birth date holds letter O in a digit position; an explicit repair would be proposed", rec=dict(dob="880314"),
        mrz=_post(lambda l1, l2: (l1, td.tamper(l2, 16, "O"))), outcomes={"dateOfBirth": A}, recon=REV, reasons=("AMBIGUOUS_VALUE:dateOfBirth", "MRZ_REPAIR_PROPOSED"))
    add("ambiguous-mrz-letter-I-in-expiry", "ambiguous", "MRZ expiry date holds letter I in a digit position; an explicit repair would be proposed", rec=dict(exp="310101"),
        mrz=_post(lambda l1, l2: (l1, td.tamper(l2, 23, "I"))), outcomes={"dateOfExpiry": A}, recon=REV, reasons=("AMBIGUOUS_VALUE:dateOfExpiry", "MRZ_REPAIR_PROPOSED"))
    add("unreadable-viz-number", "unreadable", "printed number unreadable; the MRZ is valid and must NOT fill it", viz=_setv(passportNumber="#?~"),
        outcomes={"passportNumber": V}, recon=INC, viz_status={"passportNumber": "UNREADABLE"}, viz_value_none=("passportNumber",))
    add("unreadable-viz-date", "unreadable", "printed date of birth unreadable", viz=_setv(dateOfBirth="??/??/????"),
        outcomes={"dateOfBirth": V}, recon=INC, viz_status={"dateOfBirth": "UNREADABLE"}, viz_value_none=("dateOfBirth",))
    add("viz-label-without-value", "unreadable", "number label printed, value absent", viz=_setv(passportNumber=""), outcomes={"passportNumber": V}, recon=INC,
        viz_status={"passportNumber": "MISSING"}, viz_value_none=("passportNumber",))
    add("viz-field-not-printed", "unreadable", "surname absent from the page", viz=_setv(surname=None), outcomes={"surname": V}, recon=INC,
        viz_status={"surname": "MISSING"}, viz_value_none=("surname",))
    add("mrz-absent", "unreadable", "no MRZ on the page", no_mrz=True, outcomes={f: MR for f in REQUIRED}, recon=INC, reasons=("MRZ_NOT_FOUND",), mrz_value_none=REQUIRED)
    add("mrz-illegal-character", "unreadable", "MRZ line 2 holds a character outside the MRZ alphabet: no pair of MRZ lines is located",
        mrz=_post(lambda l1, l2: (l1, td.tamper(l2, 5, "?"))), outcomes={f: MR for f in REQUIRED}, recon=INC, reasons=("MRZ_NOT_FOUND",), mrz_value_none=REQUIRED)
    add("mrz-short-line", "unreadable", "MRZ line 2 is one character short", mrz=_post(lambda l1, l2: (l1, l2[:-1])), outcomes={f: MR for f in REQUIRED}, recon=INC,
        reasons=("MRZ_STRUCTURE_INVALID:LINE2_LENGTH",), mrz_value_none=REQUIRED)
    add("composite-check-digit-only-failed", "validation", "only the composite check digit fails; every compared field still agrees",
        mrz=_post(lambda l1, l2: (l1, td.bump(l2, 44))), recon=REV, reasons=("MRZ_CHECK_INVALID:composite",))
    add("invalid-viz-date", "validation", "printed date of birth is not a calendar date", rec=dict(dob="880228"), viz=_setv(dateOfBirth="31/02/1988"),
        outcomes={"dateOfBirth": A}, recon=REV, viz_status={"dateOfBirth": "INVALID"})
    add("invalid-mrz-date", "validation", "MRZ birth date has month 13 (check digit recomputed, so it is internally consistent but not a date)", rec=dict(dob="880314"),
        mrz=lambda r: mrz_for(r, dob="881301"), outcomes={"dateOfBirth": A}, recon=REV, reasons=("AMBIGUOUS_VALUE:dateOfBirth",))
    add("ambiguous-century-birth", "validation", "two-digit birth year 15 has two plausible centuries; the printed year does not make the MRZ unambiguous",
        rec=dict(dob="150615", birth_century="20"), outcomes={"dateOfBirth": A}, recon=REV, reasons=("AMBIGUOUS_VALUE:dateOfBirth",))
    add("viz-year-outside-mrz-candidates", "validation", "printed year 2088 vs MRZ 88: YY/MM/DD agree but 2088 is not a plausible century for the MRZ date", rec=dict(dob="880314"),
        viz=_setv(dateOfBirth="14/03/2088"), outcomes={"dateOfBirth": A}, recon=REV, reasons=("AMBIGUOUS_VALUE:dateOfBirth",))
    add("partial-mrz-date", "validation", "MRZ birth date carries a filler (unknown part)", rec=dict(dob="880314"), mrz=lambda r: mrz_for(r, dob="88<314"),
        outcomes={"dateOfBirth": U}, recon=REV, reasons=("UNRESOLVED_MAPPING:dateOfBirth",))
    add("unsupported-sex-printed-X", "mapping", "printed sex X: the sources do not document its MRZ form", rec=dict(sex="M"), viz=_setv(sex="X"),
        outcomes={"sex": U}, recon=REV, reasons=("UNRESOLVED_MAPPING:sex",))
    add("unsupported-sex-mrz-filler", "mapping", "MRZ sex is the unspecified filler, printed sex is M", rec=dict(sex="M"), mrz=lambda r: mrz_for(r, sex="<"),
        outcomes={"sex": U}, recon=REV, reasons=("UNRESOLVED_MAPPING:sex",))
    add("unsupported-nationality", "mapping", "printed nationality FRENCH vs MRZ IND: only INDIAN/IND is documented for this project", viz=_setv(nationality="FRENCH"),
        outcomes={"nationality": U}, recon=REV, reasons=("UNRESOLVED_MAPPING:nationality",))
    add("missing-printed-only-field", "missing", "place of birth absent: a field with no MRZ counterpart cannot make the page inconsistent", viz=_setv(placeOfBirth=None),
        viz_status={"placeOfBirth": "MISSING"}, viz_value_none=("placeOfBirth",))
    add("missing-both-given-names", "missing", "no given names printed and none in the MRZ (single-name holder or unread): both representations absent",
        viz=_setv(givenNames=None), mrz=lambda r: mrz_for(r, given=""), outcomes={"givenNames": B}, recon=INC, viz_status={"givenNames": "MISSING"},
        viz_value_none=("givenNames",), mrz_value_none=("givenNames",))
    add("printed-given-names-but-mrz-empty", "missing", "given names printed but the MRZ carries none: a contradiction, not an unavailable source",
        mrz=lambda r: mrz_for(r, given=""), outcomes={"givenNames": X}, recon=REV, contradiction=("givenNames",), reasons=("MISMATCH:givenNames",))
    add("nothing-readable", "missing", "no VIZ field and no MRZ", viz=lambda v, r: [v.__setitem__(k, None) for k in list(v)], no_mrz=True,
        outcomes={**{f: B for f in REQUIRED}, **{f: N for f in VIZ_ONLY}}, recon=INC, viz_value_none=tuple(printed(Rec("A", "B", "Z1", "000101", "F", "300101")).keys()),
        mrz_value_none=REQUIRED)
    add("technical-failure", "technical", "the caller reports an OCR engine failure: a processing failure, not a document contradiction", technical="OCR_ENGINE_ERROR",
        outcomes={}, recon=ERR, reasons=("TECHNICAL_FAILURE:OCR_ENGINE_ERROR",))
    return s


# materialise
def materialise(sc: Scn, rec: Rec) -> dict[str, Any]:
    if sc.rec:
        rec = replace(rec, **sc.rec)
    viz = printed(rec)
    if sc.viz:
        sc.viz(viz, rec)
    mrz = None if sc.no_mrz else (sc.mrz(rec) if sc.mrz else mrz_for(rec))
    outcomes = {**{f: M for f in REQUIRED}, **{f: N for f in VIZ_ONLY}}
    if sc.technical:
        outcomes = {}
    outcomes.update(sc.outcomes or {})
    return {"viz": viz, "mrz": {"line1": mrz[0], "line2": mrz[1]} if mrz else None, "technical": sc.technical,
            "expect": {"outcomes": outcomes, "reconciliation": sc.recon, "vizStatus": sc.viz_status or {}, "reasonsInclude": list(sc.reasons),
                       "qualifiers": sc.qualifiers or {}, "vizValueNone": list(sc.viz_value_none), "mrzValueNone": list(sc.mrz_value_none),
                       "contradiction": list(sc.contradiction)}}


def generate() -> list[dict[str, Any]]:
    cases: list[dict[str, Any]] = []
    for sc in scenarios():
        for p, tpl in TEXT_PERSONS.items():
            c = materialise(sc, rec_for_person(p))
            cases.append({"id": f"{sc.id}--p{p:02d}", "scenario": sc.id, "family": sc.family, "description": sc.desc, "evidenceTier": "TD3_CONFORMANCE",
                          "personSeed": f"P{p:02d}", "split": td.PERSON_SPLIT[p], "template": tpl, "relation": RELATION_FOR_TEMPLATE[tpl], **c})
    # the 8 pages from Phase 4.2 whose printed number was altered (the cases the old extractor mostly missed), as text-level regression cases
    for i, p in enumerate(img.IMG_PERSONS):
        t = img.truth(i, tamper="number")
        tpl = p[6]
        cases.append({"id": f"regression-altered-number--img{i:02d}", "scenario": "regression-altered-number", "family": "regression-altered-number",
                      "description": "Phase 4.2 page img-p%02d-clean-viztamper: printed number differs from the MRZ" % i, "evidenceTier": "TD3_CONFORMANCE",
                      "personSeed": f"IMG{i:02d}", "split": img.TEMPLATES[tpl], "template": tpl, "relation": RELATION_FOR_TEMPLATE[tpl],
                      "viz": t["viz"], "mrz": t["mrz"], "technical": None,
                      "expect": {"outcomes": {**{f: M for f in REQUIRED}, **{f: N for f in VIZ_ONLY}, "passportNumber": X}, "reconciliation": REV, "vizStatus": {},
                                 "reasonsInclude": ["MISMATCH:passportNumber"], "qualifiers": {}, "vizValueNone": [], "mrzValueNone": [], "contradiction": ["passportNumber"]}})
    return cases


# synthetic OCR lines
def _box(text: str, x: float, y: float, size: float, score: float, mono: bool = False) -> OcrLine:
    w = len(text) * size * (0.60 if mono else 0.55)
    return OcrLine(text, score, x, y, x + w, y + size * 1.2)


def synthetic_lines(viz: dict, mrz: Optional[dict], template: str) -> list[OcrLine]:
    """Describe one mock page as OCR lines, using the geometry of the project-drawn template (images.render).  value None = nothing printed;
    value "" = label printed, value absent.  Value scores differ per field so a score can be traced to its field."""
    out: list[OcrLine] = []
    for k, (label, key) in enumerate(img.ROWS):
        if key not in viz or viz[key] is None:
            continue
        val, score = str(viz[key]), round(0.90 + 0.005 * k, 4)
        if template == "MOCK_A":
            y = 62 + k * 38
            out.append(_box(label, 50, y, 22, 0.99))
            if val:
                out.append(_box(val, 330, y - 3, 28, score))
        elif template == "MOCK_B":
            col, row = k % 2, k // 2
            x, y = 50 + col * 470, 66 + row * 78
            out.append(_box(label, x, y, 20, 0.99))
            if val:
                out.append(_box(val, x, y + 26, 30, score))
        else:
            y = 64 + k * 38
            if val:
                out.append(_box(val, 50, y - 3, 28, score))
            out.append(_box(label, 560, y, 22, 0.99))
    if mrz:
        out.append(_box(mrz["line1"], 40, 470, 30, 0.96, mono=True))
        out.append(_box(mrz["line2"], 40, 522, 30, 0.95, mono=True))
    return sorted(out, key=lambda l: (round(l.y0 / 12), l.x0))


def write_fixtures() -> dict[str, Any]:
    doc = {"schema": "passport-reconciliation-cases/1", "today": td.TODAY,
           "note": "Fictitious values. Expectations are declared per scenario (recon_cases.py), not recorded from the extractor.", "cases": generate()}
    FIXTURE.write_text(json.dumps(doc, indent=1), encoding="utf8")
    return doc


def load_fixtures() -> dict[str, Any]:
    return json.loads(FIXTURE.read_text(encoding="utf8"))


if __name__ == "__main__":
    d = write_fixtures()
    print(len(d["cases"]), "cases ->", FIXTURE)
