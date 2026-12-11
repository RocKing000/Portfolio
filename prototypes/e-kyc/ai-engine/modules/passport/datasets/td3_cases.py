"""Deterministic fictitious TD3 fixtures (evidence tiers TD3_CONFORMANCE and SYNTHETIC_INDIAN_FIELD_SEMANTICS).

Independence: the expected results are NOT recorded from the parser.  They are stated per case from the ICAO rules
(`oracle_*` helpers below use their own check-digit implementation, verified against the published ICAO examples) and from the
composite-digit rule "positions 1-10, 14-20, 22-43".  All identities are invented; passport numbers start with 'Z'.
"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Any, Optional

TODAY = "2026-12-07"
FIXTURE_DIR = Path(__file__).resolve().parents[1] / "tests" / "fixtures" / "td3"

# independent oracle
_VALUES = {**{str(i): i for i in range(10)}, **{chr(65 + i): 10 + i for i in range(26)}, "<": 0}


def ref_cd(s: str) -> str:
    """Reference check digit (separate implementation from modules/passport/mrz.py)."""
    total = 0
    for i, c in enumerate(s):
        weight = 7 if i % 3 == 0 else (3 if i % 3 == 1 else 1)
        total += _VALUES[c] * weight
    return str(total % 10)


assert ref_cd("L898902C3") == "6" and ref_cd("740812") == "2" and ref_cd("120415") == "9" and ref_cd("ZE184226B<<<<<") == "1"

PERSONS = [  # (surname, given names, number, dob YYMMDD, sex, expiry YYMMDD): fictitious
    ("DEMOSURNAMEA", "FIRSTA MIDA", "Z1000001", "880314", "F", "310101"),
    ("DEMOSURNAMEB", "FIRSTB", "Z1000002", "751122", "M", "290630"),
    ("DEMOSURNAMEC", "FIRSTC MIDC LASTC", "Z1000003", "990805", "F", "330915"),
    ("DE DEMOD", "FIRSTD", "Z1000004", "650228", "M", "280228"),
    ("DEMOSURNAMEE", "FIRSTE", "Z1000005", "010718", "F", "341231"),
    ("DEMOSURNAMEF", "FIRSTF MIDF", "Z1000006", "820930", "M", "300415"),
    ("DEMOSURNAMEG", "FIRSTG", "Z1000007", "930101", "F", "320820"),
    ("DEMOSURNAMEH", "FIRSTH", "Z1000008", "700606", "M", "271105"),
    ("DEMOSURNAMEI", "FIRSTI MIDI", "Z1000009", "850419", "F", "330302"),
    ("DEMOSURNAMEJ", "FIRSTJ", "Z1000010", "790911", "M", "290727"),
    ("DEMOSURNAMEK", "FIRSTK", "Z1000011", "960228", "F", "310612"),
    ("DEMOSURNAMEL", "FIRSTL MIDL", "Z1000012", "680815", "M", "280919"),
]
N_PERSONS = len(PERSONS)
# person -> split (leakage control is by person; all cases built from one person stay together)
PERSON_SPLIT = {**{i: "train" for i in range(8)}, 8: "calibration", 9: "calibration", 10: "locked_test", 11: "locked_test"}


def name_field(surname: str, given: str) -> str:
    return (f"{surname.replace(' ', '<')}<<{given.replace(' ', '<')}" if given else surname.replace(" ", "<")).ljust(39, "<")[:39]


def build(person: int, *, number=None, dob=None, sex=None, exp=None, nat="IND", state="IND", optional="", code="P<", name=None,
          surname=None, given=None, opt_cd=None) -> tuple[str, str]:
    s, g, n, d, x, e = PERSONS[person]
    s, g = (surname if surname is not None else s), (given if given is not None else g)
    number = n if number is None else number
    dob, sex, exp = (d if dob is None else dob), (x if sex is None else sex), (e if exp is None else exp)
    l1 = f"{code}{state}{name if name is not None else name_field(s, g)}"
    num = number.ljust(9, "<")
    opt = optional.ljust(14, "<")
    opt_cd = opt_cd if opt_cd is not None else (ref_cd(opt) if optional else "0")
    l2 = f"{num}{ref_cd(num)}{nat}{dob}{ref_cd(dob)}{sex}{exp}{ref_cd(exp)}{opt}{opt_cd}"
    comp = l2[0:10] + l2[13:20] + l2[21:43]
    return l1, l2 + ref_cd(comp)


def tamper(line: str, pos1: int, ch: str) -> str:
    return line[:pos1 - 1] + ch + line[pos1:]


def bump(line: str, pos1: int) -> str:
    return tamper(line, pos1, str((int(line[pos1 - 1]) + 1) % 10))


ALL_VALID = {"documentNumber": "VALID", "birthDate": "VALID", "expiryDate": "VALID", "optionalData": "VALID", "composite": "VALID"}
# which check-digit POSITIONS fall inside the composite span (ICAO Part 4: 1-10, 14-20, 22-43)
IN_COMPOSITE = {10, 20, 28, 43}


def oracle_checks(l2: str) -> dict[str, str]:
    """Expected check-digit grades computed with the independent reference implementation (used where simultaneous failures can cancel)."""
    def g(data, d):
        return "VALID" if ref_cd(data) == d else "INVALID"
    opt = l2[28:42]
    opt_grade = ("VALID" if l2[42] in "0<" else "INVALID") if set(opt) == {"<"} else g(opt, l2[42])
    return {"documentNumber": g(l2[0:9], l2[9]), "birthDate": g(l2[13:19], l2[19]), "expiryDate": g(l2[21:27], l2[27]),
            "optionalData": opt_grade, "composite": g(l2[0:10] + l2[13:20] + l2[21:43], l2[43])}


def inv(*names: str) -> dict[str, str]:
    return {**ALL_VALID, **{n: "INVALID" for n in names}}


_cases: list[dict[str, Any]] = []


def add(family: str, cid: str, desc: str, person: int, l1: str, l2: str, expect: dict, *, tier="TD3_CONFORMANCE", mode="strict",
        viz: Optional[dict] = None, expect_cmp: Optional[dict] = None, must_stay_invalid_after_repair: bool = False, extra: Optional[dict] = None):
    _cases.append({"id": cid, "family": family, "tier": tier, "description": desc, "person": person, "personSeed": f"P{person:02d}",
                   "line1": l1, "line2": l2, "mode": mode, "expect": expect, "viz": viz, "expectComparison": expect_cmp,
                   "mustStayInvalidAfterRepair": must_stay_invalid_after_repair, **(extra or {})})


def viz_for(person: int, **kw) -> dict:
    s, g, n, d, x, e = PERSONS[person]
    fmt = lambda yymmdd, c: f"{yymmdd[4:]}/{yymmdd[2:4]}/{c}{yymmdd[:2]}"  # noqa: E731
    base = {"passportNumber": n, "surname": s, "givenNames": g, "dateOfBirth": fmt(d, "19" if int(d[:2]) > 26 else "20"),
            "dateOfExpiry": fmt(e, "20"), "sex": x, "nationality": "INDIAN"}
    base.update(kw)
    return base


def generate() -> list[dict[str, Any]]:
    _cases.clear()
    ok = {"status": "PARSED", "checks": ALL_VALID, "all_checks_valid": True, "issues": []}

    # valid records (family: valid)
    for i in range(N_PERSONS):
        l1, l2 = build(i)
        add("valid", f"td3-valid-{i:02d}", "valid fictitious record", i, l1, l2, {**ok, "issuing_state": "IND", "document_number": PERSONS[i][2]})
    l1, l2 = build(0, sex="<")
    add("valid", "td3-valid-sex-filler", "sex unspecified '<' is a legal MRZ value", 0, l1, l2, {**ok, "sex": "<"})
    l1, l2 = build(1, given="")
    add("valid", "td3-valid-no-given-names", "surname only: parses, but GIVEN_NAMES_EMPTY is reported", 1, l1, l2,
        {"status": "PARSED", "checks": ALL_VALID, "all_checks_valid": True, "issues": ["GIVEN_NAMES_EMPTY"]})
    l1, l2 = build(2, optional="AB1234567890")
    add("valid", "td3-valid-optional-data", "personal number present: its own check digit applies", 2, l1, l2,
        {**ok, "optional_data_present": True})
    l1, l2 = build(3, number="Z123456")
    add("valid", "td3-valid-short-number", "7-character number padded with fillers", 3, l1, l2, {**ok, "document_number": "Z123456"})
    l1, l2 = build(4, surname="LONGSURNAME" * 3, given="GIVEN" * 4)
    add("valid", "td3-valid-name-field-full", "name field fills all 39 positions: may be truncated", 4, l1, l2,
        {**ok, "name_maybe_truncated": True})
    l1, l2 = build(5, surname="SMITH JONES", given="ANNE MARIE")
    add("valid", "td3-valid-compound-names", "hyphen/space components become '<' components", 5, l1, l2, {**ok, "surname": "SMITH JONES", "given_names": "ANNE MARIE"})
    l1, l2 = "P<UTOERIKSSON<<ANNA<MARIA<<<<<<<<<<<<<<<<<<<", "L898902C36UTO7408122F1204159ZE184226B<<<<<10"
    add("valid", "td3-valid-icao-specimen", "ICAO Doc 9303 Part 4 appendix specimen (fictitious State UTO)", 6, l1, l2,
        {**ok, "issuing_state": "UTO", "optional_data_present": True})
    l1, l2 = build(7, opt_cd="<")
    add("valid", "td3-valid-optional-filler-cd", "unused optional field with '<' check digit is also legal", 7, l1, l2, {**ok})

    # structure
    base1, base2 = build(8)
    for cid, desc, a, b, issue in [
        ("td3-len-l1-43", "line 1 one character short", base1[:-1], base2, "LINE1_LENGTH"),
        ("td3-len-l1-45", "line 1 one character long", base1 + "<", base2, "LINE1_LENGTH"),
        ("td3-len-l2-43", "line 2 one character short", base1, base2[:-1], "LINE2_LENGTH"),
        ("td3-len-l2-45", "line 2 one character long", base1, base2 + "<", "LINE2_LENGTH"),
        ("td3-len-l1-empty", "line 1 empty, line 2 present", "", base2, "LINE1_LENGTH"),
        ("td3-charset-lower", "lower-case letter in line 2", base1, tamper(base2, 1, "z"), "LINE2_ILLEGAL_CHARACTER"),
        ("td3-charset-space", "space inside line 1", tamper(base1, 12, " "), base2, "LINE1_ILLEGAL_CHARACTER"),
        ("td3-charset-hyphen", "hyphen inside line 1 (not allowed in the MRZ)", tamper(base1, 12, "-"), base2, "LINE1_ILLEGAL_CHARACTER"),
        ("td3-charset-accent", "accented letter in line 2", base1, tamper(base2, 3, "É"), "LINE2_ILLEGAL_CHARACTER"),
        ("td3-code-not-P", "document code I (ID card) in a TD3-length record", tamper(base1, 1, "I"), base2, "DOCUMENT_CODE_NOT_PASSPORT"),
        ("td3-code-V", "document code V", tamper(base1, 1, "V"), base2, "DOCUMENT_CODE_NOT_PASSPORT"),
    ]:
        add("structure", cid, desc, 8, a, b, {"status": "INVALID_STRUCTURE", "issues_include": [issue], "checks": {}})
    add("structure", "td3-absent", "no MRZ at all", 8, "", "", {"status": "NOT_PRESENT", "issues": ["MRZ_NOT_PRESENT"], "checks": {}})

    # each check digit invalidated separately.  A digit inside the composite span also breaks the composite.
    p = 0
    l1, l2 = build(p)
    for name, pos in (("documentNumber", 10), ("birthDate", 20), ("expiryDate", 28), ("optionalData", 43), ("composite", 44)):
        broken = bump(l2, pos)
        bad = (name,) + (("composite",) if pos in IN_COMPOSITE else ())
        add("checkdigit-single", f"td3-cd-{name}", f"only the {name} check digit altered", p, l1, broken,
            {"status": "PARSED", "checks": inv(*bad), "all_checks_valid": False}, mode="strict")
    # data altered, check digit untouched
    add("checkdigit-single", "td3-cd-number-data-altered", "a digit of the passport number changed", p, l1, tamper(l2, 4, "9" if l2[3] != "9" else "8"),
        {"status": "PARSED", "checks": inv("documentNumber", "composite"), "all_checks_valid": False})

    # several simultaneous failures
    p = 1
    l1, l2 = build(p)
    m1 = bump(bump(l2, 10), 20)           # weights 7 and 3 inside the composite sum cancel (delta 10): the composite may stay VALID
    m2 = bump(bump(bump(l2, 20), 28), 43)
    m3 = bump(bump(bump(bump(l2, 10), 20), 28), 43)
    m3 = m3[:43] + str((int(ref_cd(m3[0:10] + m3[13:20] + m3[21:43])) + 1) % 10)       # composite digit made wrong against the altered data
    for cid, desc, mutated in (("td3-cd-multi-number-birth", "number and birth check digits both wrong", m1),
                               ("td3-cd-multi-birth-expiry-optional", "three field check digits wrong", m2),
                               ("td3-cd-multi-all", "all five check digits wrong", m3)):
        exp = oracle_checks(mutated)
        add("checkdigit-multi", cid, desc, p, l1, mutated, {"status": "PARSED", "checks": exp, "all_checks_valid": False})

    # dates
    def dated(cid, desc, person, key, value, birth=None, expiry=None, **extra):
        l1_, l2_ = build(person, **{key: value})
        add("dates", cid, desc, person, l1_, l2_, {"status": "PARSED", "checks": ALL_VALID,
            **({"birth": birth} if birth else {}), **({"expiry": expiry} if expiry else {}), "issues_include": extra.get("issues", [])})
    dated("td3-date-birth-ambiguous-10", "birth yy=10: 1910 (age 116) and 2010 both plausible", 2, "dob", "100101",
          birth={"ambiguous": True, "iso": None, "candidates": ["1910-01-01", "2010-01-01"]})
    dated("td3-date-birth-ambiguous-20", "birth yy=20: 1920 and 2020 both plausible", 3, "dob", "200315",
          birth={"ambiguous": True, "iso": None, "candidates": ["1920-03-15", "2020-03-15"]})
    dated("td3-date-birth-1990", "birth yy=90 only 1990 is plausible", 4, "dob", "900814", birth={"ambiguous": False, "iso": "1990-08-14"})
    dated("td3-date-birth-2005", "birth yy=05: 1905 is older than 120 years, so only 2005", 5, "dob", "050609", birth={"ambiguous": False, "iso": "2005-06-09"})
    dated("td3-date-birth-month13", "month 13", 6, "dob", "901301", birth={"valid_calendar": False, "iso": None}, issues=["BIRTH_DATE_NOT_A_DATE"])
    dated("td3-date-birth-day32", "day 32", 7, "dob", "900132", birth={"valid_calendar": False, "iso": None}, issues=["BIRTH_DATE_NOT_A_DATE"])
    dated("td3-date-birth-30feb", "30 February", 8, "dob", "900230", birth={"valid_calendar": False, "iso": None}, issues=["BIRTH_DATE_NOT_A_DATE"])
    dated("td3-date-birth-29feb-nonleap", "29 Feb in 1901 and 2001: neither is a leap year", 9, "dob", "010229", birth={"valid_calendar": False, "iso": None}, issues=["BIRTH_DATE_NOT_A_DATE"])
    dated("td3-date-birth-29feb-2000", "29 Feb 2000 exists, 29 Feb 1900 does not: resolves to 2000", 10, "dob", "000229", birth={"valid_calendar": True, "iso": "2000-02-29"})
    dated("td3-date-birth-partial", "unknown day filled with '<' is never completed", 11, "dob", "9008<<", birth={"valid_calendar": False, "iso": None, "partial": True}, issues=["BIRTH_DATE_NOT_A_DATE"])
    dated("td3-date-birth-all-filler", "entirely unknown birth date", 0, "dob", "<<<<<<", birth={"valid_calendar": False, "iso": None, "partial": True}, issues=["BIRTH_DATE_NOT_A_DATE"])
    dated("td3-date-expiry-1999", "expiry yy=99 is 1999 inside the provisional window", 1, "exp", "990101", expiry={"iso": "1999-01-01"})
    dated("td3-date-expiry-2034", "expiry yy=34", 2, "exp", "340731", expiry={"iso": "2034-07-31"})
    dated("td3-date-expiry-implausible", "expiry yy=70: 1970 too old and 2070 too far, no plausible century", 3, "exp", "700101",
          expiry={"valid_calendar": True, "iso": None, "candidates": []})
    dated("td3-date-expiry-month00", "expiry month 00", 4, "exp", "340001", expiry={"valid_calendar": False, "iso": None}, issues=["EXPIRY_DATE_NOT_A_DATE"])

    # empty and filler fields
    l1, l2 = build(5, number="")
    add("fillers", "td3-fill-number-empty", "document number entirely fillers: check digit 0 verifies, number empty", 5, l1, l2,
        {"status": "PARSED", "document_number": "", "checks": ALL_VALID})
    l1, l2 = build(6, nat="<<<")
    add("fillers", "td3-fill-nationality", "nationality fillers (outside every check digit)", 6, l1, l2, {"status": "PARSED", "nationality": "<<<", "checks": ALL_VALID})
    l1, l2 = build(7, name="<" * 39)
    add("fillers", "td3-fill-name-empty", "name field all fillers: SURNAME_EMPTY and GIVEN_NAMES_EMPTY", 7, l1, l2,
        {"status": "PARSED", "checks": ALL_VALID, "issues_include": ["SURNAME_EMPTY", "GIVEN_NAMES_EMPTY"]})
    l1, l2 = build(8, sex="X")
    add("fillers", "td3-sex-X", "sex 'X' is not an MRZ value (F, M or '<')", 8, l1, l2, {"status": "PARSED", "checks": ALL_VALID, "issues_include": ["SEX_NOT_M_F_OR_FILLER"]})

    # OCR character confusion.  strict = parse as read; repair = explicit position-class repair proposal.
    def confusion(cid, desc, person, l2_read, expected_repairs, valid_after_repair, stay_invalid=False, strict_valid=False, strict_extra=None):
        l1_, true_l2 = build(person)
        add("confusion", cid + "-strict", desc + " (strict parse: never repaired)", person, l1_, l2_read,
            {"status": "PARSED", "repairs": [], "all_checks_valid": strict_valid, **(strict_extra or {})}, mode="strict")
        add("confusion", cid + "-repair", desc + " (explicit repair proposal)", person, l1_, l2_read,
            {"status": "PARSED", "repairs": expected_repairs, "all_checks_valid": valid_after_repair, "decision": "MANUAL_REVIEW_REQUIRED" if expected_repairs else None},
            mode="repair", must_stay_invalid_after_repair=stay_invalid)
    # person 0: dob 880314, exp 310101 ; line 2 positions: dob 14-19, exp 22-27, nationality 11-13
    _, t = build(0)
    assert t[15] == "0"
    confusion("td3-conf-O0-dob", "O read for 0 in the birth date", 0, tamper(t, 16, "O"), [[2, 16, "O", "0"]], True)
    # person 1: dob 751122, exp 290630 -> '1' read as 'I' in dob (pos 16 is '1')
    _, t = build(1)
    confusion("td3-conf-I1-dob", "I read for 1 in the birth date", 1, tamper(t, 16, "I"), [[2, 16, "I", "1"]], True)
    # person 2: dob 990805 -> '8' read as 'B' (pos 17)
    _, t = build(2)
    confusion("td3-conf-B8-dob", "B read for 8 in the birth date", 2, tamper(t, 17, "B"), [[2, 17, "B", "8"]], True)
    # person 3: dob 650229, exp 280228 -> '5' (dob pos 15) read as 'S'
    _, t = build(3)
    confusion("td3-conf-S5-dob", "S read for 5 in the birth date", 3, tamper(t, 15, "S"), [[2, 15, "S", "5"]], True)
    # person 5: expiry 300415 -> '4' none; use dob 820930 '0' at pos 18 read as 'O' -> expect repair
    _, t = build(5)
    assert t[15] == "0"
    confusion("td3-conf-O0-dob2", "O read for 0 in the birth date (second case)", 5, tamper(t, 16, "O"), [[2, 16, "O", "0"]], True)
    # hazard: the true digit was '3' (position 18) but OCR produced 'O'; the position-class repair proposes '0', which is WRONG and must not verify
    assert t[17] == "3"
    confusion("td3-conf-false-repair", "O read where the true digit was 3: the proposed repair is wrong and stays invalid", 5, tamper(t, 18, "O"),
              [[2, 18, "O", "0"]], False, stay_invalid=True)
    # nationality: 'I' read as '1' at position 11
    _, t = build(6)
    # nationality (positions 11-13) lies outside every check digit: the misread is INVISIBLE to the checks, strict parse keeps '1ND'
    confusion("td3-conf-1I-nationality", "1 read for I in the nationality letters (not covered by any check digit)", 6, tamper(t, 11, "1"),
              [[2, 11, "1", "I"]], True, strict_valid=True, strict_extra={"nationality": "1ND"})
    # passport number: O for 0 (position 8 of 'Z1000007' -> index 7 is '7'); use person 4: 'Z1000005': position 3 is '0'
    _, t = build(4)
    confusion("td3-conf-O0-number", "O read for 0 inside the passport number: never repaired, stays invalid", 4, tamper(t, 3, "O"), [], False, stay_invalid=True)
    # character with no repair mapping in a digit position
    _, t = build(7)
    confusion("td3-conf-unmapped", "'X' in a digit position has no repair mapping: stays invalid", 7, tamper(t, 16, "X"), [], False, stay_invalid=True)

    # VIZ / MRZ comparison (tier TD3_CONFORMANCE: rules on consistency only)
    def cmp_case(cid, desc, person, viz, expected, mrz_kw=None, l2_mut=None):
        l1_, l2_ = build(person, **(mrz_kw or {}))
        if l2_mut:
            l2_ = l2_mut(l2_)
        add("viz-mrz", cid, desc, person, l1_, l2_, {"status": "PARSED"}, viz=viz, expect_cmp=expected)
    A, D, U = "AGREE", "DISAGREE", "UNRESOLVED_MAPPING"
    allagree = dict.fromkeys(["passportNumber", "surname", "givenNames", "dateOfBirth", "dateOfExpiry", "sex", "nationality"], A)
    cmp_case("td3-cmp-agree", "every field agrees", 0, viz_for(0), allagree)
    cmp_case("td3-cmp-number", "passport number differs by one digit", 1, viz_for(1, passportNumber="Z1000099"), {**allagree, "passportNumber": D})
    cmp_case("td3-cmp-number-confusion", "VIZ number with I for 1 is NOT equal (no equivalence)", 2, viz_for(2, passportNumber="ZI000003"), {**allagree, "passportNumber": D})
    cmp_case("td3-cmp-dob", "birth day differs", 3, viz_for(3, dateOfBirth="01/03/1965"), {**allagree, "dateOfBirth": D})
    cmp_case("td3-cmp-expiry-year", "expiry year differs by 10", 4, viz_for(4, dateOfExpiry="31/12/2024"), {**allagree, "dateOfExpiry": D})
    cmp_case("td3-cmp-surname", "surname differs", 5, viz_for(5, surname="OTHERNAME"), {**allagree, "surname": D})
    cmp_case("td3-cmp-given", "given names differ", 6, viz_for(6, givenNames="OTHER"), {**allagree, "givenNames": D})
    cmp_case("td3-cmp-sex-flip", "sex differs M vs F", 7, viz_for(7, sex="F"), {**allagree, "sex": D})
    cmp_case("td3-cmp-sex-T", "VIZ sex T: mapping to the MRZ is undocumented -> unresolved", 8, viz_for(8, sex="T"), {**allagree, "sex": U})
    cmp_case("td3-cmp-sex-X", "VIZ sex X: undocumented -> unresolved", 9, viz_for(9, sex="X"), {**allagree, "sex": U})
    cmp_case("td3-cmp-sex-filler", "MRZ sex '<' (unspecified) against VIZ M: no documented mapping -> unresolved", 10, viz_for(10, sex="M"),
             {**allagree, "sex": U}, mrz_kw={"sex": "<"})
    cmp_case("td3-cmp-nationality-other", "nationality BRITISH: only INDIAN<->IND is documented -> unresolved", 11, viz_for(11, nationality="BRITISH"), {**allagree, "nationality": U})
    cmp_case("td3-cmp-nationality-IND", "VIZ nationality IND agrees", 0, viz_for(0, nationality="IND"), allagree)
    cmp_case("td3-cmp-date-iso", "VIZ date in ISO form is not normalised silently -> unresolved", 1, viz_for(1, dateOfBirth="1975-11-22"), {**allagree, "dateOfBirth": U})
    cmp_case("td3-cmp-date-short", "VIZ date with one-digit day/month -> unresolved", 2, viz_for(2, dateOfBirth="5/8/1999"), {**allagree, "dateOfBirth": U})
    cmp_case("td3-cmp-date-separators", "dd-mm-yyyy and dd.mm.yyyy are accepted", 3, viz_for(3, dateOfBirth="28-02-1965", dateOfExpiry="28.02.2028"), allagree)
    cmp_case("td3-cmp-apostrophe", "apostrophe omitted per ICAO", 4, viz_for(4, surname="DEMO'SURNAME", givenNames="FIRSTE"), {**allagree, "surname": A},
             mrz_kw={"surname": "DEMOSURNAME"})
    cmp_case("td3-cmp-hyphen", "hyphen becomes a component separator", 5, viz_for(5, surname="SMITH-JONES", givenNames="ANNE-MARIE"),
             {**allagree, "surname": A, "givenNames": A}, mrz_kw={"surname": "SMITH JONES", "given": "ANNE MARIE"})
    cmp_case("td3-cmp-truncated", "MRZ name truncated: VIZ given names agree by prefix", 6,
             viz_for(6, surname="DEMOSURNAMEG", givenNames="G" * 40), {**allagree, "surname": A, "givenNames": "AGREE_MRZ_MAY_BE_TRUNCATED"},
             mrz_kw={"surname": "DEMOSURNAMEG", "given": "G" * 40})
    cmp_case("td3-cmp-mrz-unreliable", "expiry check digit wrong: expiry comparison is MRZ_UNRELIABLE", 7, viz_for(7),
             {**allagree, "dateOfExpiry": "MRZ_UNRELIABLE"}, l2_mut=lambda s: bump(s, 28))
    cmp_case("td3-cmp-viz-missing", "VIZ surname absent", 8, viz_for(8, surname=None), {**allagree, "surname": "VIZ_MISSING"})
    l1_, l2_ = build(9)
    add("viz-mrz", "td3-cmp-mrz-unavailable", "no MRZ read: every comparison MRZ_UNAVAILABLE", 9, "", "", {"status": "NOT_PRESENT"},
        viz=viz_for(9), expect_cmp=dict.fromkeys(allagree, "MRZ_UNAVAILABLE"))

    # synthetic Indian field semantics (decision-layer reasons).  stubReasons = reasons with a stub layout so ONLY the other rules run.
    def sem(cid, desc, person, viz, reasons_stub, *, l_mut=None, mrz_kw=None, capture=(), outcome_stub=None):
        l1_, l2_ = build(person, **(mrz_kw or {}))
        if l_mut:
            l1_, l2_ = l_mut(l1_, l2_)
        add("semantics", cid, desc, person, l1_, l2_, {"status": None}, tier="SYNTHETIC_INDIAN_FIELD_SEMANTICS", viz=viz,
            extra={"expectDecisionStub": {"outcome": outcome_stub or ("EXTRACTION_COMPLETE" if not reasons_stub else "MANUAL_REVIEW_REQUIRED"), "reasons": reasons_stub},
                   "captureIssues": list(capture)})
    sem("sem-complete", "consistent fictitious record: nothing blocks, but the real layout is unresolved", 0, viz_for(0), [])
    sem("sem-optional-fields-missing", "place of birth, issue date and place of issue absent: not blocking", 1, viz_for(1), [])
    sem("sem-required-missing-surname", "surname missing from the visual zone", 2, viz_for(2, surname=None), ["FIELD_MISSING:surname"])
    sem("sem-issuer-not-ind", "MRZ issuing state is not IND", 3, viz_for(3), ["MRZ_ISSUER_NOT_IND"], mrz_kw={"state": "GBR"})
    sem("sem-expired", "expiry date in the past", 4, viz_for(4, dateOfExpiry="15/04/2024"), ["DOCUMENT_EXPIRED"], mrz_kw={"exp": "240415"})
    sem("sem-birth-ambiguous", "two-digit birth year admits two centuries", 10, viz_for(10, dateOfBirth="01/01/2010"), ["BIRTH_CENTURY_AMBIGUOUS"], mrz_kw={"dob": "100101"})
    sem("sem-sex-T", "VIZ sex T cannot be mapped", 11, viz_for(11, sex="T"), ["VIZ_MRZ_UNRESOLVED:sex"])
    sem("sem-number-disagree", "VIZ passport number differs from the MRZ", 8, viz_for(8, passportNumber="Z1000099"), ["VIZ_MRZ_DISAGREE:passportNumber"])
    sem("sem-blur-fields-unread", "blur and unreadable sex/nationality: recapture", 9, viz_for(9, sex=None, nationality=None), ["BLURRY", "FIELD_NOT_READ:sex", "FIELD_NOT_READ:nationality"],
        capture=["BLURRY"], outcome_stub="RECAPTURE_REQUIRED", l_mut=lambda a, b: ("", ""))
    sem("sem-check-digit-failed", "MRZ check digit fails", 5, viz_for(5), ["CHECK_DOCUMENTNUMBER_INVALID", "CHECK_COMPOSITE_INVALID", "VIZ_MRZ_UNRESOLVED:passportNumber"], l_mut=lambda a, b: (a, bump(b, 10)))
    return list(_cases)


# passport-number semantics
# Tier C format cases.  Only the 8-character length is evidenced (MEA 2017 table); the letter+7-digit shape is a PROJECT RULE.
NUMBER_FORMAT_CASES = [
    {"id": "num-ok", "value": "Z1234567", "projectRuleValid": True, "evidence": "PROJECT_RULE"},
    {"id": "num-7digits", "value": "1234567", "projectRuleValid": False, "evidence": "PROJECT_RULE"},
    {"id": "num-lower", "value": "z1234567", "projectRuleValid": False, "evidence": "PROJECT_RULE"},
    {"id": "num-9chars", "value": "Z12345678", "projectRuleValid": False, "evidence": "PROJECT_RULE"},
    {"id": "num-two-letters", "value": "ZZ123456", "projectRuleValid": False, "evidence": "PROJECT_RULE"},
]


def write_fixtures() -> dict[str, Any]:
    cases = generate()
    doc = {"schema": "passport-td3-fixtures/1", "today": TODAY, "oracle": "independent reference check digit + ICAO composite rule",
           "note": "All values fictitious. Expected results are stated per case from the ICAO rules, not recorded from the parser.",
           "personSplit": {f"P{k:02d}": v for k, v in PERSON_SPLIT.items()}, "numberFormatCases": NUMBER_FORMAT_CASES, "cases": cases}
    FIXTURE_DIR.mkdir(parents=True, exist_ok=True)
    (FIXTURE_DIR / "cases.json").write_text(json.dumps(doc, indent=1, ensure_ascii=False), encoding="utf8")
    return doc


def load_fixtures() -> dict[str, Any]:
    return json.loads((FIXTURE_DIR / "cases.json").read_text(encoding="utf8"))


if __name__ == "__main__":
    d = write_fixtures()
    print(len(d["cases"]), "cases")
