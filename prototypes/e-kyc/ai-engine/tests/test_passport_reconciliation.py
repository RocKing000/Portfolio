"""Phase 4.3: independent VIZ and MRZ extraction, field-level reconciliation, and the regression for the 8 altered-number pages.
Evaluation-only: nothing here touches the live OCR route, and every value is fictitious."""
import inspect
import json
import random
import re
from datetime import date
from pathlib import Path

import pytest

from modules.catalogue import load_catalogue
from modules.field_extraction.extractors import extract_passport
from modules.field_extraction.text import Lines
from modules.ocr.engines import OcrLine, check_rapidocr_models
from modules.ocr.pipeline import _all_aliases
from modules.passport import comparison, mrz, mrz_source, reconciliation as R, viz as V
from modules.passport.datasets import build as dbuild, images as gen, recon_build, recon_cases as rc, td3_cases, validate
from modules.passport.evaluation import reconciliation as E, runner

ROOT = Path(__file__).resolve().parents[1]
FIX = rc.load_fixtures()
CASES = FIX["cases"]
TODAY = date.fromisoformat(td3_cases.TODAY)


def run(case):
    lines = rc.synthetic_lines(case["viz"], case["mrz"], case["template"])
    v = V.extract_viz(lines, relation=case["relation"])
    s = mrz_source.extract_mrz(lines, TODAY)
    return lines, v, s, R.reconcile(v, s, technical_failure=case["technical"])


# fixtures
def test_fixture_file_is_exactly_what_the_generator_produces():
    assert rc.generate() == CASES


def test_fixture_ids_unique_and_every_case_declares_expectations():
    ids = [c["id"] for c in CASES]
    assert len(ids) == len(set(ids)) and len(ids) >= 140
    assert all(c["expect"]["reconciliation"] for c in CASES)


@pytest.mark.parametrize("case", CASES, ids=[c["id"] for c in CASES])
def test_every_deterministic_reconciliation_fixture_matches_its_declared_result(case):
    r = E.evaluate_fixture(case)
    assert r["passed"], (case["id"], r["problems"], r["invariantViolations"])


def test_every_required_outcome_is_exercised_by_the_fixtures():
    seen = {o for c in CASES for o in c["expect"]["outcomes"].values()}
    assert seen == set(R.OUTCOMES)
    assert {c["expect"]["reconciliation"] for c in CASES} == set(R.RESULTS)


def test_splits_are_by_person_and_template_with_no_leakage():
    by_p, by_t = {}, {}
    for c in CASES:
        by_p.setdefault(c["personSeed"], set()).add(c["split"])
        by_t.setdefault(c["template"], set()).add(c["split"])
    assert all(len(v) == 1 for v in by_p.values()) and all(len(v) == 1 for v in by_t.values())
    assert {c["split"] for c in CASES} == {"train", "calibration", "locked_test"}


# independent extraction
def test_neither_extractor_takes_the_other_source_as_an_input():
    assert list(inspect.signature(V.extract_viz).parameters) == ["lines", "aliases", "relation"]
    assert list(inspect.signature(mrz_source.extract_mrz).parameters) == ["lines", "today"]
    src = (ROOT / "modules/passport/viz.py").read_text(encoding="utf8")
    assert "mrz_source" not in src and "from .mrz" not in src and "import mrz" not in src      # the VIZ module cannot see the MRZ parser


def test_viz_extraction_is_unaffected_by_what_the_mrz_says():
    base = next(c for c in CASES if c["scenario"] == "consistent" and c["template"] == "MOCK_A")
    other = dict(base, mrz={"line1": base["mrz"]["line1"], "line2": td3_cases.bump(base["mrz"]["line2"], 8)})
    _, v1, _, _ = run(base)
    _, v2, _, _ = run(other)
    assert {k: (f.status, f.value) for k, f in v1.fields.items()} == {k: (f.status, f.value) for k, f in v2.fields.items()}


def test_mrz_extraction_is_unaffected_by_what_the_viz_says():
    base = next(c for c in CASES if c["scenario"] == "consistent" and c["template"] == "MOCK_B")
    other = dict(base, viz={**base["viz"], "passportNumber": "Z9999999", "surname": "SOMEONEELSE"})
    s1 = mrz_source.extract_mrz(rc.synthetic_lines(base["viz"], base["mrz"], base["template"]), TODAY)
    s2 = mrz_source.extract_mrz(rc.synthetic_lines(other["viz"], other["mrz"], other["template"]), TODAY)
    assert s1.result == s2.result and s1.result.all_checks_valid


def test_mrz_lines_are_set_aside_before_the_viz_is_read():
    c = next(c for c in CASES if c["scenario"] == "consistent")
    _, v, _, _ = run(c)
    assert v.mrz_lines_excluded == 2
    assert V.looks_like_mrz(c["mrz"]["line1"]) and V.looks_like_mrz(c["mrz"]["line2"])


@pytest.mark.parametrize("scn", ["unreadable-viz-number", "viz-label-without-value", "viz-field-not-printed"])
def test_an_unread_viz_field_is_never_filled_from_the_mrz(scn):
    for c in (c for c in CASES if c["scenario"] == scn):
        _, v, s, r = run(c)
        fld = {"unreadable-viz-number": "passportNumber", "viz-label-without-value": "passportNumber", "viz-field-not-printed": "surname"}[scn]
        assert v.fields[fld].value is None and r.fields[fld].viz_value is None
        assert r.fields[fld].mrz_value is not None                  # the MRZ side still holds its own reading
        assert r.outcome(fld) == R.VIZ_UNAVAILABLE and r.result == R.INCOMPLETE


def test_uncertain_characters_are_not_silently_normalised():
    st, code, value, proposed, shape = V.interpret("passportNumber", "Z3OOO7OO")
    assert (st, value, proposed, shape) == (V.AMBIGUOUS, "Z3OOO7OO", "Z3000700", False)         # as read; the substitution is a separate proposal
    st, _, value, proposed, _ = V.interpret("dateOfBirth", "14/O3/1988")
    assert (st, value, proposed) == (V.AMBIGUOUS, "14/O3/1988", "14/03/1988")
    st, _, value, proposed, _ = V.interpret("surname", "SM1TH")
    assert (st, value, proposed) == (V.AMBIGUOUS, "SM1TH", "SMITH")
    assert V.interpret("passportNumber", "Z2000001")[0] == V.READ
    assert V.interpret("dateOfExpiry", "31/02/2030")[0] == V.INVALID


@pytest.mark.parametrize("confusable_viz,mrz_number", [("Z3OOO7OO", "Z3000700"), ("Z3I00I0I", "Z3100101")])
def test_o0_and_i1_are_never_treated_as_equal(confusable_viz, mrz_number):
    c = next(c for c in CASES if c["scenario"] == "consistent" and c["template"] == "MOCK_A")
    l1, l2 = td3_cases.build(0, number=mrz_number)
    case = dict(c, viz={**c["viz"], "passportNumber": confusable_viz}, mrz={"line1": l1, "line2": l2})
    r = run(case)[3]
    assert r.outcome("passportNumber") == R.AMBIGUOUS_VALUE and r.result == R.REVIEW_REQUIRED
    assert comparison.compare({"passportNumber": confusable_viz}, mrz.parse_td3(l1, l2, TODAY))["passportNumber"].status == comparison.DISAGREE


def test_viz_value_extraction_is_per_field_with_its_own_confidence():
    c = next(c for c in CASES if c["scenario"] == "consistent" and c["template"] == "MOCK_A")
    _, v, s, r = run(c)
    scores = {f.confidence for n, f in v.fields.items() if f.status == V.READ}
    assert len(scores) > 5                                            # not one shared number
    assert r.fields["passportNumber"].viz_confidence == v.fields["passportNumber"].confidence
    assert r.fields["passportNumber"].mrz_confidence == s.confidence


def test_explicit_mrz_repair_is_a_separate_proposal_and_forces_review():
    c = next(c for c in CASES if c["scenario"] == "ambiguous-mrz-letter-O-in-dob")
    _, _, s, r = run(c)
    assert s.repair_proposed and s.repair_proposal.repairs and s.result.repairs == []        # the strict result carries no repair
    assert s.result.checks["birthDate"] == mrz.INVALID                                       # strict grading unchanged
    assert "MRZ_REPAIR_PROPOSED" in r.reasons and r.result == R.REVIEW_REQUIRED
    assert r.outcome("dateOfBirth") == R.AMBIGUOUS_VALUE


# reconciliation rules
def test_no_invariant_is_violated_anywhere_in_the_fixtures():
    res = E.evaluate_fixtures(CASES)
    assert not [r["id"] for r in res if r["invariantViolations"]]


def test_missing_data_never_becomes_agreement():
    for c in CASES:
        _, v, s, r = run(c)
        for n, f in r.fields.items():
            if f.required and f.outcome == R.MATCH:
                assert f.viz_status == V.READ and f.viz_value and f.mrz_value, (c["id"], n)


def test_agreement_requires_equality_under_the_field_rule_property():
    rng = random.Random(7)
    base = next(c for c in CASES if c["scenario"] == "consistent" and c["template"] == "MOCK_A")
    for _ in range(150):
        a = "Z" + "".join(rng.choice("0123456789") for _ in range(7))
        b = a if rng.random() < 0.5 else "Z" + "".join(rng.choice("0123456789") for _ in range(7))
        l1, l2 = td3_cases.build(0, number=b)
        r = run(dict(base, viz={**base["viz"], "passportNumber": a}, mrz={"line1": l1, "line2": l2}))[3]
        assert (r.outcome("passportNumber") == R.MATCH) == (a == b)
        if a != b:
            assert r.outcome("passportNumber") == R.MISMATCH and r.result == R.REVIEW_REQUIRED


def test_both_candidates_are_preserved_on_a_mismatch():
    c = next(c for c in CASES if c["scenario"] == "viz-altered-passportNumber" and c["template"] == "MOCK_C")
    r = run(c)[3]
    f = r.fields["passportNumber"]
    assert f.viz_value == c["viz"]["passportNumber"] and f.mrz_value == c["mrz"]["line2"][:8] and f.viz_value != f.mrz_value
    assert f.outcome == R.MISMATCH


def test_a_both_sides_identical_alteration_cannot_be_seen_and_is_not_called_authentic():
    c = next(c for c in CASES if c["scenario"] == "both-altered-same-number")
    r = run(c)[3]
    assert r.result == R.CONSISTENT and r.authenticity_assessed is False
    assert "authentic" not in json.dumps(r.public()).lower().replace("authenticityassessed", "")


def test_technical_failure_is_distinct_from_a_document_contradiction():
    c = next(c for c in CASES if c["scenario"] == "technical-failure")
    r = run(c)[3]
    assert r.result == R.ERROR and r.fields == {} and r.reasons == ("TECHNICAL_FAILURE:OCR_ENGINE_ERROR",)
    boom = R.reconcile(V.VizResult({}, "", 0), mrz_source.extract_mrz([], TODAY))
    assert boom.result in (R.INCOMPLETE, R.ERROR) and boom.result != R.REVIEW_REQUIRED


def test_there_is_no_reject_outcome_and_no_numeric_threshold():
    assert set(R.RESULTS) == {"RECONCILIATION_CONSISTENT", "RECONCILIATION_REVIEW_REQUIRED", "RECONCILIATION_INCOMPLETE", "RECONCILIATION_ERROR"}
    assert not any("REJECT" in x or "FRAUD" in x for x in R.OUTCOMES + R.RESULTS)
    src = (ROOT / "modules/passport/reconciliation.py").read_text(encoding="utf8")
    assert not re.search(r"[<>]=?\s*0?\.\d", src)                      # no confidence cut-off anywhere in the decision


def test_review_precedes_incomplete_so_a_contradiction_is_never_masked_by_a_missing_field():
    c = next(c for c in CASES if c["scenario"] == "viz-altered-passportNumber" and c["template"] == "MOCK_A")
    case = dict(c, viz={**c["viz"], "surname": None})
    r = run(case)[3]
    assert r.outcome("passportNumber") == R.MISMATCH and r.outcome("surname") == R.VIZ_UNAVAILABLE and r.result == R.REVIEW_REQUIRED


def test_printed_only_fields_do_not_decide_the_result():
    c = next(c for c in CASES if c["scenario"] == "missing-printed-only-field")
    r = run(c)[3]
    assert r.outcome("placeOfBirth") == R.NO_MRZ_COUNTERPART and r.result == R.CONSISTENT


# regression: the 8 altered-number pages
REG = [c for c in CASES if c["scenario"] == "regression-altered-number"]


def test_there_are_exactly_eight_regression_cases_one_per_original_page():
    assert len(REG) == 8 and {c["personSeed"] for c in REG} == {f"IMG{i:02d}" for i in range(8)}


@pytest.mark.parametrize("case", REG, ids=[c["id"] for c in REG])
def test_each_altered_number_is_detected_as_a_mismatch(case):
    r = run(case)[3]
    assert r.outcome("passportNumber") == R.MISMATCH and r.result == R.REVIEW_REQUIRED
    assert r.fields["passportNumber"].viz_value != r.fields["passportNumber"].mrz_value


def test_the_legacy_extractor_hides_six_of_the_eight_and_the_new_path_hides_none():
    """Root-cause pin.  Same OCR lines: the Phase 2 extractor takes the passport number from the MRZ whenever the printed one is not associated, so a
    later VIZ/MRZ comparison would compare the MRZ with itself.  The new path keeps both candidates.  The legacy code is NOT modified by this phase."""
    spec = load_catalogue().documents["PASSPORT"]
    legacy_sources = []
    for c in REG:
        lines = rc.synthetic_lines(c["viz"], c["mrz"], c["template"])
        f = extract_passport(Lines(lines, _all_aliases(spec)), spec).fields["passportNumber"]
        legacy_sources.append((f.source, f.value == c["viz"]["passportNumber"]))
        assert run(c)[3].outcome("passportNumber") == R.MISMATCH
    assert [s for s, _ in legacy_sources].count("mrz") == 6 and [ok for _, ok in legacy_sources].count(True) == 2


def test_regression_pages_are_byte_identical_to_the_phase42_pages():
    rows = json.loads(recon_build.MANIFEST.read_text("utf8"))["samples"]
    main = {r["sampleId"]: r["sha256"] for r in json.loads(dbuild.MANIFEST.read_text("utf8"))["samples"] if "sha256" in r}
    reg = [r for r in rows if r["regressionOf"]]
    assert len(reg) == 8 and all(main[r["regressionOf"]] == r["sha256"] for r in reg)


models_ok = all(check_rapidocr_models().values())


@pytest.mark.skipif(not models_ok, reason="OCR model files not present")
def test_the_eight_original_pages_are_detected_end_to_end_with_the_real_ocr_engine():
    from modules.ocr.engines import RapidOcrEngine
    rows, ann = E.load_image_inputs()
    reg = [r for r in rows if r.get("regressionOf")]
    eng = RapidOcrEngine(threads=2, pool_size=1)
    eng.initialise()
    cat = load_catalogue()
    out = [E.evaluate_page(r, ann[r["sampleId"]], eng, cat) for r in reg]
    assert len(out) == 8 and all(o["status"] == "PROCESSED" for o in out)
    assert all(o["outcomes"]["passportNumber"] == R.MISMATCH for o in out)                 # none hidden by source precedence
    assert not any(o["result"] == R.CONSISTENT for o in out)
    assert all(not o["invariantViolations"] for o in out)


# meta-tests: the suite can fail
def test_the_fixtures_would_catch_an_extractor_that_fills_a_missing_viz_field_from_the_mrz(monkeypatch):
    real = V.extract_viz

    def leaky(lines, aliases=None, relation=V.GENERIC):
        res = real(lines, aliases, relation)
        number = mrz_source.extract_mrz(lines, TODAY).result.document_number
        f = res.fields["passportNumber"]
        if number and f.status in (V.MISSING, V.UNREADABLE):
            res.fields["passportNumber"] = V.VizField("passportNumber", V.READ, None, number, None, 0.99, "MRZ", True)
        return res
    monkeypatch.setattr(V, "extract_viz", leaky)
    failing = [c["id"] for c in CASES if not E.evaluate_fixture(c)["passed"]]
    assert any("unreadable-viz-number" in i or "viz-label-without-value" in i for i in failing)


def test_the_fixtures_would_catch_a_reconciler_that_lets_one_source_win(monkeypatch):
    real = R._reconcile_field

    def mrz_wins(name, vf, src, cmp):
        rec = real(name, vf, src, cmp)
        if rec.outcome == R.MISMATCH:
            return R.FieldRecord(**{**rec.__dict__, "outcome": R.MATCH})
        return rec
    monkeypatch.setattr(R, "_reconcile_field", mrz_wins)
    failing = [c["id"] for c in CASES if not E.evaluate_fixture(c)["passed"]]
    assert len(failing) >= 40 and any(i.startswith("regression-altered-number") for i in failing)


# privacy
def test_repr_and_public_views_carry_no_values():
    c = next(c for c in CASES if c["scenario"] == "consistent" and c["template"] == "MOCK_A")
    lines, v, s, r = run(c)
    blob = repr(v) + repr(s) + repr(r) + json.dumps(v.public()) + json.dumps(s.public()) + json.dumps(r.public())
    for secret in (c["viz"]["passportNumber"], c["viz"]["surname"], c["viz"]["givenNames"], c["mrz"]["line1"], c["mrz"]["line2"], "15/06", c["viz"]["dateOfBirth"]):
        assert secret not in blob, secret


def test_diagnostics_mask_the_passport_number_and_nothing_else_leaks():
    c = next(c for c in CASES if c["scenario"] == "viz-altered-passportNumber")
    r = run(c)[3]
    d = json.dumps(r.diagnostic())
    assert c["viz"]["passportNumber"] not in d and R.mask_number(c["viz"]["passportNumber"]) in d
    assert R.mask_number("Z1000001") == "Z*****01" and R.mask_number("ABC") == "***" and R.mask_number(None) is None
    assert c["viz"]["surname"] not in d


def test_new_modules_do_no_logging_and_never_print():
    for name in ("viz", "mrz_source", "reconciliation"):
        src = (ROOT / f"modules/passport/{name}.py").read_text(encoding="utf8")
        assert "import logging" not in src and not re.search(r"(^|\s)print\(", src), name


def test_reports_never_contain_identifiers_or_printed_values(tmp_path):
    doc, code = runner.run(tmp_path, skip_images=True, limit=None, threads=1)
    assert code == 0
    blob = (tmp_path / "evaluation_results.json").read_text(encoding="utf8") + (tmp_path / "evaluation_report.md").read_text(encoding="utf8")
    forbidden = {c["viz"]["passportNumber"] for c in CASES} | {c["viz"]["surname"] for c in CASES} | {c["mrz"]["line1"] for c in CASES if c["mrz"]}
    forbidden |= {"Z3000700", "Z3100101", "TESTVILLE", "TESTCITY"}
    for f in (x for x in forbidden if isinstance(x, str) and len(x) >= 5):
        assert f not in blob, f
    assert doc["integrity"]["reconciliationFixtureFailures"] == [] and doc["integrity"]["reconciliationInvariantViolations"] == 0


# evaluation harness and corpus
def test_runner_reports_reconciliation_inside_the_existing_tiers_without_combining_them(tmp_path):
    doc, _ = runner.run(tmp_path, skip_images=True, limit=None, threads=1)
    assert list(doc["tiers"]) == list(runner.TIERS)
    names = {m["metric"] for m in doc["tiers"]["TD3_CONFORMANCE"]["metrics"]}
    assert {"reconciliation_altered_value_detection", "reconciliation_false_mismatch_rate", "reconciliation_technical_failure_rate_pages"} <= names
    assert all(m["evidenceTier"] == t for t, s in doc["tiers"].items() for m in s["metrics"])
    assert doc["tiers"]["VERIFIED_INDIAN_LAYOUT"]["metrics"] == []
    assert doc["tiers"]["TD3_CONFORMANCE"]["samples"] == 100          # Phase 4.2 tier counts unchanged
    det = next(m for m in doc["tiers"]["TD3_CONFORMANCE"]["metrics"] if m["metric"] == "reconciliation_altered_value_detection")["value"]
    assert det["reportedAsMatchOnAlteredField"] == 0 and det["pageIncorrectlyReportedConsistent"] == 0
    assert det["detectedAsMismatch"] + det["notMismatchButFlaggedForHumans"] == det["alteredSamples"]


def test_all_critical_field_disagreements_in_the_deterministic_fixtures_are_detected():
    res = E.evaluate_fixtures(CASES)
    sm = E.summarise_fixtures(res, CASES)
    a = sm["altered"]
    assert a["reportedAsMatchOnAlteredField"] == 0 and a["pageIncorrectlyReportedConsistent"] == 0 and sm["falseMismatchRate"]["k"] == 0
    for r in res:                           # a clean MISMATCH wherever the representations simply differ and both are well-formed
        want = next(c for c in CASES if c["id"] == r["id"])["expect"]
        for f, o in want["outcomes"].items():
            if o == R.MISMATCH:
                assert r["outcomes"][f] == R.MISMATCH, (r["id"], f)


def test_reconciliation_image_manifest_is_valid_and_leak_free():
    rows = json.loads(recon_build.MANIFEST.read_text("utf8"))["samples"]
    assert validate.validate_corpus(rows) == [] and len(rows) == 72
    assert all(r["specimenMarking"] and not r["indianSpecimenClaim"] for r in rows)
    assert not recon_build.IMAGE_DIR.is_relative_to(ROOT / "modules")      # images live outside the code tree and the evidence store


def test_image_inputs_are_checked_before_a_run(tmp_path, monkeypatch):
    monkeypatch.setattr(recon_build, "MANIFEST", tmp_path / "missing.json")
    with pytest.raises(E.EvaluationInputError, match="manifest missing"):
        E.load_image_inputs()


def test_image_checksum_mismatch_is_refused(tmp_path, monkeypatch):
    rows = json.loads(recon_build.MANIFEST.read_text("utf8"))["samples"]
    for r in rows:
        (tmp_path / f"{r['sampleId']}.jpg").write_bytes(b"not the original")
    monkeypatch.setattr(recon_build, "IMAGE_DIR", tmp_path)
    with pytest.raises(E.EvaluationInputError, match="checksum mismatch"):
        E.load_image_inputs()


def test_strict_parser_behaviour_is_preserved():
    """Phase 4.1 behaviour pinned from this side too: strict parsing never repairs, and the comparison module still returns its own statuses."""
    l1, l2 = td3_cases.build(0)
    bad = td3_cases.tamper(l2, 16, "O")
    strict = mrz.parse_td3(l1, bad, TODAY)
    assert strict.repairs == [] and strict.checks["birthDate"] == mrz.INVALID and strict.birth.raw == bad[13:19]
    assert mrz.parse_td3(l1, l2, TODAY).all_checks_valid
    assert comparison.compare({"passportNumber": "Z1000001"}, mrz.parse_td3(l1, l2, TODAY))["passportNumber"].status == comparison.AGREE


def test_the_new_modules_are_not_imported_by_anything_outside_the_passport_package():
    offenders = []
    for p in ROOT.rglob("*.py"):
        rel = p.relative_to(ROOT).as_posix()
        if rel.startswith((".venv", "modules/passport/", "tests/test_passport")):
            continue
        if re.search(r"passport(\.|\s+import\s+)(viz|reconciliation|mrz_source)", p.read_text(encoding="utf8", errors="ignore")):
            offenders.append(rel)
    assert offenders == []
