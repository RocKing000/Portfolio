"""Passport foundation (Phase 4.1): strict MRZ parsing, check digits, VIZ/MRZ comparison, evidence record, decision policy,
catalogue consistency and dataset-manifest rules.  Every value is fictitious (ICAO specimen or invented).  Nothing here says
anything about real-passport accuracy or authenticity."""
from datetime import date

import pytest

from modules.document_validation import validators as legacy
from modules.passport import catalogue, comparison, confidence, decision, manifest, mrz

TODAY = date(2026, 12, 7)
# ICAO Doc 9303 Part 4 Appendix specimen (fictitious State "UTO")
ICAO_L1 = "P<UTOERIKSSON<<ANNA<MARIA<<<<<<<<<<<<<<<<<<<"
ICAO_L2 = "L898902C36UTO7408122F1204159ZE184226B<<<<<10"


def build(surname="DEMO", given="SAMPLE PERSON", number="Z1234567", dob="900814", sex="F", exp="340731", state="IND", nat="IND", optional=None):
    name = f"{surname.replace(' ', '<')}<<{given.replace(' ', '<')}"
    l1 = f"P<{state}{name}".ljust(44, "<")[:44]
    num = number.ljust(9, "<")
    opt = (optional or "").ljust(14, "<")
    opt_cd = mrz.check_digit(opt) if optional else "0"
    body = f"{num}{mrz.check_digit(num)}{nat}{dob}{mrz.check_digit(dob)}{sex}{exp}{mrz.check_digit(exp)}{opt}{opt_cd}"
    comp = body[0:10] + body[13:20] + body[21:43]
    return l1, body + mrz.check_digit(comp)


# check digits
def test_check_digit_icao_examples():
    assert mrz.check_digit("L898902C3") == "6"
    assert mrz.check_digit("740812") == "2"
    assert mrz.check_digit("120415") == "9"
    assert mrz.check_digit("ZE184226B<<<<<") == "1"


def test_check_digit_filler_is_zero_and_letters_are_10_to_35():
    assert mrz.char_value("<") == 0 and mrz.char_value("A") == 10 and mrz.char_value("Z") == 35
    assert mrz.check_digit("<<<<<<") == "0"


def test_check_digit_rejects_characters_outside_the_mrz_alphabet():
    assert mrz.check_digit("ab1") is None and mrz.check_digit("A 1") is None and mrz.char_value("é") is None


# parsing
def test_icao_specimen_parses_with_every_check_valid():
    r = mrz.parse_td3(ICAO_L1, ICAO_L2, TODAY)
    assert r.parsed and r.all_checks_valid and r.issues == []
    assert r.issuing_state == "UTO" and r.name.surname == "ERIKSSON" and r.name.given_names == "ANNA MARIA"
    assert r.document_number == "L898902C3" and r.birth.iso == "1974-08-12" and r.expiry.iso == "2012-04-15"
    assert r.optional_data_present is True


def test_generated_indian_sample_parses_and_agrees_with_the_legacy_parser():
    l1, l2 = build()
    r = mrz.parse_td3(l1, l2, TODAY)
    assert r.all_checks_valid and r.issuing_state == "IND" and r.document_number == "Z1234567"
    old = legacy.parse_td3(l1, l2)
    assert old is not None and old.all_checks_valid and old.document_number == r.document_number


@pytest.mark.parametrize("l1,l2,issue", [
    ("P<IND" + "A" * 39, "X" * 43, "LINE2_LENGTH"),
    ("short", "short", "LINE1_LENGTH"),
])
def test_wrong_length_is_structural(l1, l2, issue):
    r = mrz.parse_td3(l1, l2, TODAY)
    assert r.status == "INVALID_STRUCTURE" and issue in r.issues


def test_lowercase_and_illegal_characters_are_reported_not_repaired():
    l1, l2 = build()
    r = mrz.parse_td3(l1, l2.replace("Z1234567", "z1234567"), TODAY)
    assert r.status == "INVALID_STRUCTURE" and "LINE2_ILLEGAL_CHARACTER" in r.issues


def test_first_character_must_be_P():
    l1, l2 = build()
    r = mrz.parse_td3("V" + l1[1:], l2, TODAY)
    assert r.status == "INVALID_STRUCTURE" and "DOCUMENT_CODE_NOT_PASSPORT" in r.issues


def test_missing_mrz_is_reported_explicitly():
    r = mrz.parse_td3("", "", TODAY)
    assert r.status == "NOT_PRESENT" and not r.parsed and not r.all_checks_valid


@pytest.mark.parametrize("field,pos", [("documentNumber", 9), ("birthDate", 19), ("expiryDate", 27), ("composite", 43)])
def test_a_wrong_check_digit_is_invalid_per_field(field, pos):
    l1, l2 = build()
    bad = l2[:pos] + str((int(l2[pos]) + 1) % 10) + l2[pos + 1:]
    r = mrz.parse_td3(l1, bad, TODAY)
    assert r.checks[field] == mrz.INVALID and not r.all_checks_valid and not r.field_trusted(field)


def test_altering_a_digit_makes_the_composite_and_the_field_check_fail():
    l1, l2 = build()
    tampered = l2[:2] + "9" + l2[3:]
    r = mrz.parse_td3(l1, tampered, TODAY)
    assert r.checks["documentNumber"] == mrz.INVALID and r.checks["composite"] == mrz.INVALID


def test_sex_and_nationality_are_outside_every_check_digit():
    """ICAO: the composite excludes positions 11-13 and 21.  So changing them keeps every check digit valid.  This is why a
    valid check digit must never be treated as proof of integrity."""
    l1, l2 = build()
    swapped = l2[:10] + "GBR" + l2[13:20] + "M" + l2[21:]
    r = mrz.parse_td3(l1, swapped, TODAY)
    assert r.all_checks_valid and r.nationality == "GBR" and r.sex == "M"


def test_optional_field_unused_accepts_zero_or_filler_check_digit():
    l1, l2 = build()
    for cd in ("0", "<"):
        l2x = l2[:42] + cd + l2[43]
        r = mrz.parse_td3(l1, l2x, TODAY)
        assert r.checks["optionalData"] == mrz.VALID
    r = mrz.parse_td3(l1, l2[:42] + "5" + l2[43], TODAY)
    assert r.checks["optionalData"] == mrz.INVALID


def test_optional_data_presence_only_is_exposed():
    l1, l2 = build(optional="AB12")
    r = mrz.parse_td3(l1, l2, TODAY)
    assert r.optional_data_present and r.all_checks_valid
    assert "AB12" not in repr(r)


def test_raw_name_field_is_not_in_the_repr():
    l1, l2 = build()
    assert "raw_field" not in repr(mrz.parse_td3(l1, l2, TODAY).name)


def test_invalid_sex_character_is_reported():
    l1, l2 = build(sex="X")
    assert "SEX_NOT_M_F_OR_FILLER" in mrz.parse_td3(l1, l2, TODAY).issues
    l1, l2 = build(sex="<")
    assert mrz.parse_td3(l1, l2, TODAY).sex == "<" and "SEX_NOT_M_F_OR_FILLER" not in mrz.parse_td3(l1, l2, TODAY).issues


# names
def test_name_with_multiple_components_and_no_given_names():
    n = mrz.parse_name_field("DE<SILVA<<JOAO<PEDRO" + "<" * 19)
    assert n.surname == "DE SILVA" and n.given_names == "JOAO PEDRO" and n.separator_found and not n.maybe_truncated
    n = mrz.parse_name_field("ONLYSURNAME" + "<" * 28)
    assert not n.separator_found and n.given_names == ""


def test_name_ending_in_a_letter_may_be_truncated():
    n = mrz.parse_name_field("A" * 20 + "<<" + "B" * 17)
    assert n.maybe_truncated


# dates / century
def test_two_digit_year_is_never_given_a_century_silently():
    d = mrz.century_candidates("100101", "birth", TODAY)       # 1910 (age 116) and 2010 are both plausible
    assert d.ambiguous and d.iso is None and set(d.candidates) == {"1910-01-01", "2010-01-01"}


def test_unambiguous_two_digit_years_resolve():
    assert mrz.century_candidates("900814", "birth", TODAY).iso == "1990-08-14"
    assert mrz.century_candidates("340731", "expiry", TODAY).iso == "2034-07-31"


def test_calendar_and_filler_handling():
    assert not mrz.century_candidates("901301", "birth", TODAY).valid_calendar            # month 13
    assert not mrz.century_candidates("900230", "birth", TODAY).valid_calendar            # 30 Feb
    p = mrz.century_candidates("9008<<", "birth", TODAY)
    assert p.partial and p.iso is None and not p.ambiguous
    assert mrz.century_candidates("000229", "birth", TODAY).iso == "2000-02-29"           # only 2000 is a leap year of the two
    assert not mrz.century_candidates("010229", "birth", TODAY).valid_calendar


def test_expiry_in_the_far_future_or_past_has_no_plausible_candidate():
    d = mrz.century_candidates("990101", "expiry", TODAY)      # 2099 too far ahead, 1999 within the 30-year past window
    assert d.iso == "1999-01-01"
    d = mrz.century_candidates("700101", "expiry", TODAY)      # 2070 too far, 1970 too old
    assert d.valid_calendar and d.candidates == () and d.iso is None


# repairs
def test_strict_parse_does_not_repair_ocr_confusions():
    l1, l2 = build()
    confused = l2[:14] + "O" + l2[15:]          # a letter where a digit belongs
    r = mrz.parse_td3(l1, confused, TODAY)
    assert r.parsed and r.checks["birthDate"] != mrz.VALID and not r.repairs
    assert r.birth.iso is None


def test_repair_proposals_are_explicit_and_flagged():
    l1, l2 = build()
    confused = l2[:14] + "O" + l2[15:]                       # position 15 is a digit position: '0' read as 'O'
    assert confused != l2
    r = mrz.parse_with_repairs(l1, confused, TODAY)
    assert r.repairs and r.repairs[0].original == "O" and r.repairs[0].proposed == "0" and r.repairs[0].position == 15
    assert r.all_checks_valid                                # repaired text happens to verify...
    d = decision.decide(layout_profile="X", extracted={f: "v" for f in decision.REQUIRED_FIELDS}, mrz=r, comparisons={}, today=TODAY)
    assert d.outcome == decision.MANUAL_REVIEW_REQUIRED and "MRZ_CHARACTERS_REPAIRED" in d.reasons   # ...but is never trusted silently


def test_passport_number_and_optional_fields_are_never_repaired():
    l1, l2 = build(number="Z1234567")
    _, out, repairs = mrz.propose_ocr_repairs(l1, l2[:1] + "O" + l2[2:])
    assert out[1] == "O" and all(r.position not in range(1, 10) for r in repairs)


def test_candidate_lines_do_not_alter_characters():
    l1, l2 = build()
    assert mrz.candidate_lines(["junk", l1, l2]) == (l1, l2)
    assert mrz.candidate_lines(["JUNK TEXT", "nothing here"]) is None
    assert mrz.candidate_lines([l1[:10] + " " + l1[10:], l2]) == (l1, l2)   # whitespace only


# VIZ vs MRZ
VIZ = {"passportNumber": "Z1234567", "surname": "Demo", "givenNames": "Sample Person", "dateOfBirth": "14/08/1990",
       "dateOfExpiry": "31/07/2034", "sex": "F", "nationality": "INDIAN"}


def test_matching_viz_and_mrz_agree_but_are_only_consistency():
    l1, l2 = build()
    c = comparison.compare(VIZ, mrz.parse_td3(l1, l2, TODAY))
    assert all(v.agrees for v in c.values()), c


def test_disagreement_is_reported_per_field():
    l1, l2 = build()
    viz = dict(VIZ, passportNumber="Z7654321", dateOfBirth="15/08/1990")
    c = comparison.compare(viz, mrz.parse_td3(l1, l2, TODAY))
    assert c["passportNumber"].status == comparison.DISAGREE and c["dateOfBirth"].status == comparison.DISAGREE and c["surname"].agrees


def test_character_confusion_is_not_treated_as_equal():
    l1, l2 = build(number="Z1234567")
    c = comparison.compare(dict(VIZ, passportNumber="Z123456I"), mrz.parse_td3(l1, l2, TODAY))
    assert c["passportNumber"].status == comparison.DISAGREE


def test_date_comparison_needs_no_century():
    l1, l2 = build(dob="100101")
    c = comparison.compare(dict(VIZ, dateOfBirth="01/01/2010"), mrz.parse_td3(l1, l2, TODAY))
    assert c["dateOfBirth"].status == comparison.AGREE


def test_name_conventions_apostrophe_hyphen_diacritics():
    assert comparison.normalise_name_for_mrz("O'Brien") == "OBRIEN"
    assert comparison.normalise_name_for_mrz("Smith-Jones") == "SMITH JONES"
    assert comparison.normalise_name_for_mrz("Sánchez  Müller") == "SANCHEZ MULLER"
    l1, l2 = build(surname="OBRIEN", given="MARY ANN")
    c = comparison.compare(dict(VIZ, surname="O'Brien", givenNames="Mary-Ann"), mrz.parse_td3(l1, l2, TODAY))
    assert c["surname"].agrees and c["givenNames"].agrees


def test_truncated_mrz_name_agrees_by_prefix():
    longname = "A" * 30 + " " + "B" * 25
    l1, l2 = build(surname="DEMO", given=longname)
    r = mrz.parse_td3(l1, l2, TODAY)
    assert r.name.maybe_truncated
    c = comparison.compare(dict(VIZ, givenNames=longname), r)
    assert c["givenNames"].status == comparison.AGREE_PREFIX


def test_unresolved_mappings_are_not_guessed():
    l1, l2 = build(sex="<")
    c = comparison.compare(dict(VIZ, sex="T", nationality="BRITISH"), mrz.parse_td3(l1, l2, TODAY))
    assert c["sex"].status == comparison.UNRESOLVED_MAPPING and c["nationality"].status == comparison.UNRESOLVED_MAPPING


def test_unreliable_or_missing_mrz_yields_explicit_statuses():
    l1, l2 = build()
    bad = mrz.parse_td3(l1, l2[:27] + "0" + l2[28:], TODAY)      # wrong expiry check digit (likely)
    c = comparison.compare(VIZ, mrz.parse_td3("", "", TODAY))
    assert all(v.status == comparison.MRZ_UNAVAILABLE for v in c.values())
    if bad.checks["expiryDate"] != mrz.VALID:
        assert comparison.compare(VIZ, bad)["dateOfExpiry"].status == comparison.MRZ_UNRELIABLE
    assert comparison.compare(dict(VIZ, surname=None), mrz.parse_td3(l1, l2, TODAY))["surname"].status == comparison.VIZ_MISSING


# confidence record
def test_probability_requires_calibration_provenance():
    with pytest.raises(ValueError):
        confidence.FieldEvidence("passportNumber", raw_ocr_confidence=0.99, calibrated_probability=0.99)
    ev = confidence.FieldEvidence("passportNumber", raw_ocr_confidence=0.99)
    assert ev.calibrated_probability is None                      # a high raw score is not a probability


def test_calibration_must_match_field_layout_engine_and_config():
    key = confidence.CalibrationKey("passportNumber", "IND_PASSPORT_EPASSPORT_CURRENT", "rapidocr", "cfg1")
    cal = confidence.Calibration(key, "cal-set-1", 500, "isotonic")
    ev = confidence.FieldEvidence("passportNumber", raw_ocr_confidence=0.9)
    out = confidence.with_calibration(ev, 0.8, cal, layout_profile="IND_PASSPORT_EPASSPORT_CURRENT", ocr_engine="rapidocr", ocr_config="cfg1")
    assert out.calibrated_probability == 0.8 and out.raw_ocr_confidence == 0.9
    with pytest.raises(ValueError):
        confidence.with_calibration(ev, 0.8, cal, layout_profile="IND_PASSPORT_LEGACY_BOOKLET", ocr_engine="rapidocr", ocr_config="cfg1")
    with pytest.raises(ValueError):
        confidence.with_calibration(ev, 0.8, cal, layout_profile="IND_PASSPORT_EPASSPORT_CURRENT", ocr_engine="other", ocr_config="cfg1")


# decision policy
def _ok(**kw):
    l1, l2 = build()
    r = mrz.parse_td3(l1, l2, TODAY)
    base = dict(layout_profile="IND_PASSPORT_EPASSPORT_CURRENT", extracted=dict(VIZ), mrz=r, comparisons=comparison.compare(VIZ, r), today=TODAY)
    base.update(kw)
    return decision.decide(**base)


def test_complete_requires_everything_and_never_claims_authenticity():
    d = _ok()
    assert d.outcome == decision.EXTRACTION_COMPLETE and d.reasons == () and d.authenticity_assessed is False


def test_unresolved_layout_routes_to_review():
    assert _ok(layout_profile=None).outcome == decision.MANUAL_REVIEW_REQUIRED
    assert decision.UNSUPPORTED_LAYOUT in _ok(layout_profile=catalogue.UNRESOLVED).reasons


def test_disagreement_and_unresolved_mapping_route_to_review():
    l1, l2 = build()
    r = mrz.parse_td3(l1, l2, TODAY)
    c = comparison.compare(dict(VIZ, passportNumber="Z7654321"), r)
    assert "VIZ_MRZ_DISAGREE:passportNumber" in _ok(comparisons=c).reasons
    c = comparison.compare(dict(VIZ, sex="T"), r)
    assert "VIZ_MRZ_UNRESOLVED:sex" in _ok(comparisons=c).reasons


def test_failed_check_digit_and_missing_mrz_route_to_review_not_rejection():
    l1, l2 = build()
    r = mrz.parse_td3(l1, l2[:9] + "0" + l2[10:] if l2[9] != "0" else l2[:9] + "1" + l2[10:], TODAY)
    d = _ok(mrz=r, comparisons=comparison.compare(VIZ, r))
    assert d.outcome == decision.MANUAL_REVIEW_REQUIRED and "CHECK_DOCUMENTNUMBER_INVALID" in d.reasons
    d = _ok(mrz=mrz.parse_td3("", "", TODAY), comparisons={})
    assert d.outcome == decision.MANUAL_REVIEW_REQUIRED and d.reasons[0].startswith("MRZ_NOT_PARSED")


def test_ambiguous_century_and_expired_documents_go_to_review():
    l1, l2 = build(dob="100101")
    r = mrz.parse_td3(l1, l2, TODAY)
    assert "BIRTH_CENTURY_AMBIGUOUS" in _ok(mrz=r, comparisons=comparison.compare(VIZ, r)).reasons
    l1, l2 = build(exp="240101")
    r = mrz.parse_td3(l1, l2, TODAY)
    assert "DOCUMENT_EXPIRED" in _ok(mrz=r, comparisons={}).reasons


def test_capture_problem_with_unread_fields_means_recapture():
    d = _ok(extracted={"passportNumber": None}, mrz=mrz.parse_td3("", "", TODAY), comparisons={}, capture_issues=["BLURRY"])
    assert d.outcome == decision.RECAPTURE_REQUIRED and "BLURRY" in d.reasons


def test_missing_fields_without_a_capture_problem_go_to_review_not_recapture():
    d = _ok(extracted={"passportNumber": None})
    assert d.outcome == decision.MANUAL_REVIEW_REQUIRED and "FIELD_MISSING:passportNumber" in d.reasons


def test_processing_error_is_distinct_and_there_is_no_reject_outcome():
    assert _ok(processing_error=True).outcome == decision.PROCESSING_ERROR
    outcomes = {decision.EXTRACTION_COMPLETE, decision.RECAPTURE_REQUIRED, decision.MANUAL_REVIEW_REQUIRED, decision.PROCESSING_ERROR}
    assert outcomes == set(catalogue.load()["outcomes"]) and not any("REJECT" in o for o in outcomes)


# catalogue
def test_catalogue_is_internally_consistent():
    assert catalogue.validate(catalogue.load()) == []


def test_catalogue_never_claims_geometry_without_a_verified_specimen():
    cat = catalogue.load()
    for p in cat["profiles"]:
        for region, g in p["dataPage"].items():
            assert g["status"] != "VERIFIED_SPECIMEN", (p["id"], region)
            if region != "mrzRegion":
                assert g["status"] == "UNKNOWN", (p["id"], region)


def test_validator_rejects_invented_coordinates_and_persisted_text():
    import copy
    cat = copy.deepcopy(catalogue.load())
    cat["profiles"][0]["dataPage"]["photoRegion"] = {"status": "UNKNOWN", "evidence": [], "bbox": [0, 0, 1, 1]}
    cat["fields"][0]["persistRawText"] = True
    probs = catalogue.validate(cat)
    assert any("coordinates" in p for p in probs) and any("persisted" in p for p in probs)


def test_every_catalogue_field_in_the_brief_exists_and_mrz_lines_are_not_persisted():
    names = {f["name"] for f in catalogue.load()["fields"]}
    assert {"documentType", "issuingCountry", "passportNumber", "surname", "givenNames", "nationality", "sex", "dateOfBirth", "placeOfBirth",
            "dateOfIssue", "dateOfExpiry", "issuingAuthorityOrPlace", "portrait", "signature", "mrzLines", "mrzParsed", "mrzCheckDigits"} <= names
    assert all(f["persistRawText"] is False for f in catalogue.load()["fields"])


def test_layout_resolution_is_unresolved_until_evidence_exists():
    assert catalogue.resolve_layout({"profile": "IND_PASSPORT_EPASSPORT_CURRENT"}) == catalogue.UNRESOLVED
    assert catalogue.resolve_layout() == catalogue.UNRESOLVED


def test_unverified_sources_are_marked_as_such():
    s = {x["id"]: x["verification"] for x in catalogue.load()["sources"]}
    assert s["PSR-03"] == "NOT_LOCATED" and s["PSR-06"] == "NOT_LOCATED" and s["PSR-04"] == "SEARCH_SNIPPET_ONLY"
    assert s["PSR-01"] == "VERIFIED_LOCAL_TEXT"


# dataset manifest
def _row(i, split, **kw):
    r = dict(sampleId=f"s{i}", category="SYNTHETIC_SPECIMEN", layoutProfile="IND_PASSPORT_EPASSPORT_CURRENT", captureType="FLAT_SCAN",
             degradations=["none"], annotatedFields=["passportNumber"], annotationReviewer="rev1", reviewStatus="HUMAN_REVIEWED", split=split,
             sourceLicenceRef="project-synthetic", templateId=f"t{i}", personSeed=f"p{i}", specimenMarking=True)
    r.update(kw)
    return r


def test_clean_manifest_has_no_problems():
    assert manifest.validate_manifest([_row(1, "train"), _row(2, "calibration"), _row(3, "locked_test")]) == []


def test_manifest_detects_leakage_missing_review_and_missing_markings():
    rows = [_row(1, "train"), _row(2, "locked_test", templateId="t1"), _row(3, "calibration", reviewStatus="PENDING"),
            _row(4, "train", specimenMarking=False), _row(5, "train", category="CONSENTED_REAL")]
    p = manifest.validate_manifest(rows)
    assert any("leakage: templateId=t1" in x for x in p)
    assert any("s3" in x and "not human reviewed" in x for x in p)
    assert any("s4" in x and "SPECIMEN" in x for x in p)
    assert any("s5" in x and "consent" in x for x in p)
