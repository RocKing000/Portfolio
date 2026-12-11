"""Phase 4.2: passport test corpus, manifest/licence rules, split integrity and the evaluation harness.  Evaluation-only: nothing here
touches the live OCR route, and every value is fictitious."""
import copy
import json
import random
import re
from pathlib import Path

import pytest

from modules.passport import catalogue, mrz
from modules.passport.datasets import build as dbuild, images as gen, registry, td3_cases, validate
from modules.passport.evaluation import images as img_eval, metrics, runner, td3 as td3_eval

ROOT = Path(__file__).resolve().parents[1]
FIX = td3_cases.load_fixtures()
CASES = FIX["cases"]


# fixtures
def test_fixture_file_is_exactly_what_the_generator_produces():
    assert td3_cases.generate() == CASES            # reproducible, no hand edits


def test_fixture_ids_are_unique_and_every_case_has_an_expectation():
    ids = [c["id"] for c in CASES]
    assert len(ids) == len(set(ids)) and len(ids) >= 100
    assert all(c["expect"] for c in CASES)


@pytest.mark.parametrize("case", CASES, ids=[c["id"] for c in CASES])
def test_every_deterministic_fixture_matches_its_expected_result(case):
    r = td3_eval.evaluate_case(case)
    assert r["passed"], (case["id"], r["mismatchedKeys"])


def test_reference_check_digit_agrees_with_the_parser_implementation():
    """Two independent implementations must agree on arbitrary MRZ-alphabet strings (the oracle is not the code under test)."""
    rng = random.Random(42)
    alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789<"
    for _ in range(500):
        s = "".join(rng.choice(alphabet) for _ in range(rng.randint(1, 30)))
        assert td3_cases.ref_cd(s) == mrz.check_digit(s)


def test_acceptance_invariants_hold_across_all_fixtures():
    inv = td3_eval.invariants(CASES)
    assert inv == {"strictParsesWithRepairs": 0, "validityGainedWithoutListedRepair": 0, "repairMadeKnownInvalidRecordValid": 0,
                   "unresolvedComparisonBecameResolved": 0}


def test_the_fixtures_would_catch_a_parser_that_silently_repairs(monkeypatch):
    """Meta-test: replace the strict parser with one that repairs characters silently; the suite must notice."""
    real = mrz.parse_td3

    def sneaky(l1, l2, today=None):
        r1, r2, _ = mrz.propose_ocr_repairs(l1, l2)
        return real(r1, r2, today)
    monkeypatch.setattr(mrz, "parse_td3", sneaky)
    failing = [c["id"] for c in CASES if not td3_eval.evaluate_case(c)["passed"]]
    assert any(i.endswith("-strict") for i in failing)


def test_all_fixture_identities_are_fictitious():
    text = json.dumps(CASES)
    assert not re.search(r"\b[0-9]{12}\b", text)                      # no Aadhaar-shaped numbers
    for p in td3_cases.PERSONS:
        assert p[2].startswith("Z1") and (p[0].startswith(("DEMO", "DE DEMO")))
    for p in gen.IMG_PERSONS:
        assert p[2].startswith("Z2") and p[0].startswith("IMG")


def test_repairs_never_touch_passport_number_or_optional_fields():
    for c in CASES:
        if c["mode"] == "repair" and len(c["line2"]) == 44:
            _, _, repairs = mrz.propose_ocr_repairs(c["line1"], c["line2"])
            assert all(not (1 <= r.position <= 9 or 29 <= r.position <= 42) for r in repairs if r.line == 2)


def test_decision_never_rejects_and_semantics_tier_never_reaches_complete_with_the_real_layout():
    for c in CASES:
        if c["tier"] == "SYNTHETIC_INDIAN_FIELD_SEMANTICS":
            r = td3_eval.evaluate_case(c)
            assert r["observed"]["real_outcome"] in ("MANUAL_REVIEW_REQUIRED", "RECAPTURE_REQUIRED")


# registry / licences
def test_registry_is_consistent_and_no_third_party_dataset_was_imported():
    reg = registry.load()
    assert registry.validate(reg) == []
    third = [d for d in reg["datasets"] if d["id"] != "DS-PROJECT-GENERATED"]
    assert {d["id"] for d in third} >= {"DS-DOCXPAND-25K", "DS-MIDV-2020", "DS-MIDV-500"}
    assert all(d["importStatus"] == "NOT_APPROVED_FOR_IMPORT" and d["importedImages"] == 0 for d in third)


def test_unverifiable_licences_are_never_approved():
    bad = copy.deepcopy(registry.load())
    d = next(x for x in bad["datasets"] if x["id"] == "DS-MIDV-2020")
    d["importStatus"] = "APPROVED_FOR_IMPORT"
    assert any("approved without a verified licence" in p for p in registry.validate(bad))
    d["importStatus"], d["importedImages"] = "NOT_APPROVED_FOR_IMPORT", 5
    assert any("not approved" in p for p in registry.validate(bad))


def test_docxpand_licence_facts_are_recorded_as_read():
    d = registry.by_id()["DS-DOCXPAND-25K"]
    assert "NonCommercial-ShareAlike" in d["licenceName"] and "MIT" in d["licenceName"]
    assert d["hasIndianPassportTemplate"] is False and d["importedImages"] == 0


# manifest validator
def _row(i, **kw):
    r = {"sampleId": f"s{i}", "datasetId": "DS-PROJECT-GENERATED", "sourceRef": "x", "evidenceTier": "TD3_CONFORMANCE", "category": "SYNTHETIC",
         "licenceStatus": "PROJECT_GENERATED", "passportProfile": None, "templateId": None, "personSeed": f"P{i}", "captureType": "TEXT_RECORD",
         "degradations": [], "expected": {"a": 1}, "reviewStatus": "RULE_DERIVED_NOT_HUMAN_REVIEWED", "split": "train", "processingStatus": "READY",
         "limitations": "l"}
    r.update(kw)
    return r


def test_clean_rows_validate():
    assert validate.validate_corpus([_row(1), _row(2, split="calibration"), _row(3, split="locked_test")]) == []


@pytest.mark.parametrize("mutation,needle", [
    ({"datasetId": None}, "missing datasetId"),
    ({"datasetId": "DS-UNKNOWN"}, "unknown dataset"),
    ({"expected": {}}, "missing expected annotations"),
    ({"reviewStatus": "PENDING"}, "unreviewed ground truth"),
    ({"datasetId": "DS-DOCXPAND-25K"}, "not approved for import"),
    ({"indianSpecimenClaim": True}, "labelled as an Indian passport specimen"),
    ({"passportProfile": "IND_PASSPORT_EPASSPORT_CURRENT"}, "Indian layout profile"),
    ({"evidenceTier": "VERIFIED_INDIAN_LAYOUT"}, "VERIFIED_INDIAN_LAYOUT needs"),
    ({"category": "CONSENTED"}, "consent reference"),
    ({"evidenceTier": "NOPE"}, "bad evidenceTier"),
    ({"split": "dev"}, "bad split"),
    ({"visual": True}, "SPECIMEN marking"),
])
def test_validator_detects(mutation, needle):
    probs = validate.validate_corpus([_row(1, **mutation)])
    assert any(needle in p for p in probs), probs


def test_validator_detects_duplicates_and_leakage():
    probs = validate.validate_corpus([_row(1), _row(1)])
    assert any("duplicate sampleId" in p for p in probs)
    probs = validate.validate_corpus([_row(1, templateId="T", split="train"), _row(2, templateId="T", split="locked_test")])
    assert any("leakage: templateId=T" in p for p in probs)
    probs = validate.validate_corpus([_row(1, personSeed="PX", split="train"), _row(2, personSeed="PX", split="calibration")])
    assert any("leakage: personSeed=PX" in p for p in probs)


# generated manifest
MANIFEST = json.loads(dbuild.MANIFEST.read_text(encoding="utf8"))
ROWS = MANIFEST["samples"]


def test_generated_manifest_is_valid():
    assert validate.validate_corpus(ROWS) == []


def test_no_split_leakage_and_all_three_partitions_exist_per_tier():
    for tier in ("TD3_CONFORMANCE", "SYNTHETIC_INDIAN_FIELD_SEMANTICS", "MOCK_DOCUMENT_ROBUSTNESS"):
        splits = {r["split"] for r in ROWS if r["evidenceTier"] == tier}
        assert {"train", "calibration", "locked_test"} <= splits, (tier, splits)
    for key in ("templateId", "personSeed"):
        seen: dict = {}
        for r in ROWS:
            if r.get(key):
                assert seen.setdefault(r[key], r["split"]) == r["split"], (key, r[key])


def test_every_transformed_copy_of_a_person_stays_in_one_split_and_template_is_one_split():
    imgs = [r for r in ROWS if r["evidenceTier"] == "MOCK_DOCUMENT_ROBUSTNESS" and r["captureType"].startswith("GENERATED_PAGE")]
    per_person = {}
    for r in imgs:
        per_person.setdefault(r["personSeed"], set()).add(r["split"])
    assert len(imgs) == 80 and all(len(s) == 1 for s in per_person.values())
    per_template = {}
    for r in imgs:
        per_template.setdefault(r["templateId"], set()).add(r["split"])
    assert all(len(s) == 1 for s in per_template.values()) and len(per_template) == 3


def test_nothing_is_labelled_as_a_verified_indian_specimen():
    assert MANIFEST["verifiedIndianLayoutSamples"] == 0
    assert all(r["passportProfile"] is None and not r["indianSpecimenClaim"] for r in ROWS)
    assert not any(r["evidenceTier"] == "VERIFIED_INDIAN_LAYOUT" for r in ROWS)
    assert all(r.get("specimenMarking") for r in ROWS if r.get("visual"))


def test_generated_images_carry_a_specimen_banner_and_match_their_checksums():
    for r in [r for r in ROWS if r.get("visual")][:6]:
        assert dbuild.sha((dbuild.IMAGE_DIR / f"{r['sampleId']}.jpg").read_bytes()) == r["sha256"]
    assert "SPECIMEN" in gen.BANNER and "NOT A PASSPORT" in gen.BANNER


def test_images_are_stored_outside_the_applicant_evidence_store():
    assert "passport_eval" in str(dbuild.IMAGE_DIR)
    assert not any(part in ("evidence", "storage") for part in dbuild.IMAGE_DIR.parts)


# metrics
def test_wilson_cer_and_rates():
    lo, hi = metrics.wilson(0, 10)
    assert lo == 0.0 and 0.25 < hi < 0.35
    assert metrics.wilson(0, 0) is None and metrics.rate(0, 0)["rate"] is None
    assert metrics.levenshtein("kitten", "sitting") == 3
    assert metrics.cer([("ABCD", "ABXD"), ("EF", "EF")]) == {"n": 2, "reference_chars": 6, "edits": 1, "cer": 1 / 6}
    pr = metrics.precision_recall(8, 2, 4)
    assert pr["precision"]["rate"] == 0.8 and pr["recall"]["k"] == 8 and pr["recall"]["n"] == 12


def test_calibration_metrics_are_refused_without_independent_verified_data():
    g = metrics.calibration_gate(probabilities=[0.9, 0.8], outcomes=[1, 0], independent_ground_truth=False, evidence_tier="MOCK_DOCUMENT_ROBUSTNESS", min_samples=1)
    assert g["status"] == "NOT_COMPUTED"
    g = metrics.calibration_gate(probabilities=[0.9] * 5, outcomes=[1] * 5, independent_ground_truth=True, evidence_tier="VERIFIED_INDIAN_LAYOUT", min_samples=None)
    assert g["status"] == "NOT_COMPUTED" and "minimum" in g["reason"]
    g = metrics.calibration_gate(probabilities=[0.9] * 5, outcomes=[1] * 5, independent_ground_truth=True, evidence_tier="VERIFIED_INDIAN_LAYOUT", min_samples=100)
    assert g["status"] == "NOT_COMPUTED"
    assert metrics.calibration_gate(probabilities=[], outcomes=[], independent_ground_truth=False, evidence_tier="X", min_samples=None)["status"] == "NOT_COMPUTED"


def test_brier_and_ece_formulas_when_the_gate_allows_them():
    g = metrics.calibration_gate(probabilities=[1.0, 0.0, 0.5, 0.5], outcomes=[1, 0, 1, 0], independent_ground_truth=True,
                                 evidence_tier="VERIFIED_INDIAN_LAYOUT", min_samples=4)
    assert g["status"] == "COMPUTED" and g["brier"] == round((0 + 0 + 0.25 + 0.25) / 4, 6) and g["ece"] == 0.0


# runner behaviour
def test_runner_refuses_to_run_on_missing_manifest(tmp_path, monkeypatch):
    monkeypatch.setattr(dbuild, "MANIFEST", tmp_path / "nope.json")
    with pytest.raises(img_eval.EvaluationInputError):
        runner.run(tmp_path / "out", skip_images=True, limit=None, threads=1)
    assert runner.main(["--skip-images", "--out", str(tmp_path / "o2")]) == 2


def test_image_inputs_are_checked_for_missing_files_checksums_and_annotations(tmp_path, monkeypatch):
    src = dbuild.IMAGE_DIR
    first = next(r for r in ROWS if r.get("visual"))
    monkeypatch.setattr(dbuild, "IMAGE_DIR", tmp_path)
    with pytest.raises(img_eval.EvaluationInputError, match="image missing"):
        img_eval.load_inputs()
    for f in src.iterdir():
        (tmp_path / f.name).write_bytes(f.read_bytes())
    img_eval.load_inputs()                                           # complete copy is accepted
    (tmp_path / f"{first['sampleId']}.jpg").write_bytes(b"tampered")
    with pytest.raises(img_eval.EvaluationInputError, match="checksum"):
        img_eval.load_inputs()
    (tmp_path / f"{first['sampleId']}.jpg").write_bytes((src / f"{first['sampleId']}.jpg").read_bytes())
    ann = json.loads(dbuild.ANNOTATIONS.read_text(encoding="utf8"))
    del ann["annotations"][first["sampleId"]]
    alt = tmp_path / "ann.json"
    alt.write_text(json.dumps(ann), encoding="utf8")
    monkeypatch.setattr(dbuild, "ANNOTATIONS", alt)
    with pytest.raises(img_eval.EvaluationInputError, match="annotation missing"):
        img_eval.load_inputs()


@pytest.mark.parametrize("name,payload", [("empty", b""), ("text", b"hello" * 50), ("trunc", b"\xff\xd8\xff" + b"\x00" * 50), ("gif", b"GIF89a" + b"\x00" * 100)])
def test_malformed_images_are_rejected_without_a_crash(name, payload, tmp_path, monkeypatch):
    from datetime import date
    from modules.catalogue import load_catalogue
    monkeypatch.setattr(dbuild, "IMAGE_DIR", tmp_path)
    (tmp_path / f"m-{name}.bin").write_bytes(payload)
    row = {"sampleId": f"m-{name}", "split": "train", "templateId": "MALFORMED_INPUTS", "personSeed": "NONE", "degradations": ["malformed"], "captureType": "MALFORMED_BYTES"}
    res = img_eval.evaluate_sample(row, {"malformed": True}, engine=None, cat=load_catalogue(), today=date(2026, 12, 7))
    assert res["status"] == "REJECTED" and res["rejectionCode"]


def test_skip_images_run_writes_four_separate_tiers_and_no_identifiers(tmp_path):
    doc, code = runner.run(tmp_path, skip_images=True, limit=None, threads=1)
    assert code == 0 and list(doc["tiers"]) == list(runner.TIERS)
    assert doc["tiers"]["VERIFIED_INDIAN_LAYOUT"]["metrics"] == [] and "EMPTY" in doc["tiers"]["VERIFIED_INDIAN_LAYOUT"]["statement"]
    assert doc["run"]["authenticityAssessed"] is False and doc["integrity"]["lockedTestUsedForTuning"] is False
    assert all(m["evidenceTier"] == t for t, s in doc["tiers"].items() for m in s["metrics"])
    blob = (tmp_path / "evaluation_results.json").read_text(encoding="utf8") + (tmp_path / "evaluation_report.md").read_text(encoding="utf8")
    for forbidden in ("Z1000001", "Z2000001", "DEMOSURNAME", "IMGSURNAME", "P<IND", "L898902C3"):
        assert forbidden not in blob
    for m in doc["tiers"]["TD3_CONFORMANCE"]["metrics"]:
        assert {"evidenceTier", "n", "source", "split", "annotationStatus", "limitations"} <= set(m)
    assert not any("accuracy" in k and "combined" in k for k in doc["tiers"])   # tiers are never merged


def test_no_runtime_module_imports_the_passport_package():
    offenders = []
    for p in ROOT.rglob("*.py"):
        rel = p.relative_to(ROOT).as_posix()
        if rel.startswith((".venv", "modules/passport/")) or rel.startswith("tests/test_passport") or rel == "tests/test_ocr_quality_upgrade.py":
            continue
        text = p.read_text(encoding="utf8", errors="ignore")
        if rel == "modules/ocr/pipeline.py":  # the one live entry point: only the runtime adapter, never the research modules
            text = text.replace("from modules.passport import runtime as passport", "")
        if "modules.passport" in text:
            offenders.append(rel)
    assert offenders == []                                             # scripts and services are untouched
