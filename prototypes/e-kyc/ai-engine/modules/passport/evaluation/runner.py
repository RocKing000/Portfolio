"""Repeatable evaluation runner.

    cd ai-engine
    .venv\\Scripts\\python.exe -m modules.passport.evaluation.runner [--skip-images] [--limit N] [--out DIR]

Exit codes: 0 ran and every deterministic fixture passed; 1 ran but a fixture failed; 2 refused to run (missing/invalid inputs).
Evidence tiers are NEVER combined into one figure.  Nothing in the output contains OCR text, MRZ text or identifier values.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import platform
import sys
import time
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from .. import catalogue
from ..datasets import build as dbuild, registry, td3_cases
from ..datasets import recon_cases as rec_cases
from . import images as img_eval, metrics, reconciliation as rec_eval, td3 as td3_eval

TIERS = ("TD3_CONFORMANCE", "MOCK_DOCUMENT_ROBUSTNESS", "SYNTHETIC_INDIAN_FIELD_SEMANTICS", "VERIFIED_INDIAN_LAYOUT")
DEFAULT_OUT = Path(__file__).resolve().parents[3] / "datasets" / "passport_eval" / "reports"
PKG = Path(__file__).resolve().parents[1]


def code_version() -> str:
    h = hashlib.sha256()
    for p in sorted(PKG.rglob("*.py")):
        if "evaluation" in p.parts or "__pycache__" in p.parts:
            continue
        h.update(p.relative_to(PKG).as_posix().encode() + p.read_bytes())
    return h.hexdigest()[:12]


def envelope(name: str, tier: str, *, n: int, source: str, split: str, annotation: str, limitations: str, value: Any) -> dict:
    return {"metric": name, "evidenceTier": tier, "n": n, "source": source, "split": split, "annotationStatus": annotation,
            "limitations": limitations, "value": value}


# Tier A and C
def aggregate_td3(ev: dict) -> list[dict]:
    out: list[dict] = []
    res = ev["results"]
    for tier in ("TD3_CONFORMANCE", "SYNTHETIC_INDIAN_FIELD_SEMANTICS"):
        sub = [r for r in res if r["tier"] == tier]
        lim = ("Fictitious text records; expectations are rule-derived (ICAO / MEA 2017 field table), not human annotation. Proves the code follows the "
               "stated rules; says nothing about real passports, OCR accuracy or layouts.")
        by_family: dict[str, list[bool]] = defaultdict(list)
        by_split: dict[str, list[bool]] = defaultdict(list)
        for r in sub:
            by_family[r["family"]].append(r["passed"])
            by_split[r["split"]].append(r["passed"])
        out.append(envelope("fixture_pass_rate_overall", tier, n=len(sub), source="DS-PROJECT-GENERATED / fixtures/td3/cases.json", split="all (edge-case suite)",
                            annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED", limitations=lim, value=metrics.rate(sum(r["passed"] for r in sub), len(sub))))
        out.append(envelope("fixture_pass_rate_by_family", tier, n=len(sub), source="DS-PROJECT-GENERATED", split="all",
                            annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED", limitations=lim,
                            value={f: metrics.rate(sum(v), len(v)) for f, v in sorted(by_family.items())}))
        out.append(envelope("fixture_pass_rate_by_split", tier, n=len(sub), source="DS-PROJECT-GENERATED", split="train/calibration/locked_test (by person)",
                            annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED",
                            limitations=lim + " Splits are by person; the edge-case suite is deterministic, so the split is descriptive only and was not used for tuning.",
                            value={s: metrics.rate(sum(v), len(v)) for s, v in sorted(by_split.items())}))
    c = [r for r in res if r["tier"] == "TD3_CONFORMANCE"]
    parse_cases = [r for r in c if r["family"] in ("valid", "structure", "checkdigit-single", "checkdigit-multi", "dates", "fillers", "confusion")]
    out.append(envelope("parser_correct_parsing_rate", "TD3_CONFORMANCE", n=len(parse_cases), source="td3 fixtures", split="all", annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED",
                        limitations="Per-case agreement of status, issues and fields with the stated expectation.", value=metrics.rate(sum(r["passed"] for r in parse_cases), len(parse_cases))))
    cd = [r for r in c if r["family"].startswith("checkdigit")]
    out.append(envelope("check_digit_grading_accuracy", "TD3_CONFORMANCE", n=len(cd), source="td3 fixtures (independent reference check digit)", split="all",
                        annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED", limitations="Includes simultaneous failures where the composite digit may cancel (oracle-derived).",
                        value=metrics.rate(sum(r["passed"] for r in cd), len(cd))))
    inv = [r for r in c if r["family"] in ("structure",) or (r["family"] == "checkdigit-single") or r["family"] == "checkdigit-multi"]
    out.append(envelope("invalid_record_detection", "TD3_CONFORMANCE", n=len(inv), source="td3 fixtures", split="all", annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED",
                        limitations="Structurally invalid or check-digit-failing records that were reported as not fully valid.", value=metrics.rate(sum(r["passed"] for r in inv), len(inv))))
    dates = [r for r in c if r["family"] == "dates"]
    out.append(envelope("ambiguous_date_handling", "TD3_CONFORMANCE", n=len(dates), source="td3 fixtures", split="all", annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED",
                        limitations="Provisional century windows (policy parameters, not evidence-derived).", value=metrics.rate(sum(r["passed"] for r in dates), len(dates))))
    rep = [r for r in c if r["family"] == "confusion" and r["id"].endswith("-repair")]
    out.append(envelope("explicit_repair_proposal_handling", "TD3_CONFORMANCE", n=len(rep), source="td3 fixtures", split="all", annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED",
                        limitations="Includes a false-repair hazard (a wrong proposal that must stay invalid) and number-field confusions that must never be repaired.",
                        value=metrics.rate(sum(r["passed"] for r in rep), len(rep))))
    cmpc = [r for r in c if r["family"] == "viz-mrz"]
    out.append(envelope("viz_mrz_comparison_accuracy", "TD3_CONFORMANCE", n=len(cmpc), source="td3 fixtures", split="all", annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED",
                        limitations="Statuses expected per field; undocumented mappings expected to stay UNRESOLVED_MAPPING.", value=metrics.rate(sum(r["passed"] for r in cmpc), len(cmpc))))
    out.append(envelope("passport_number_format_rule", "SYNTHETIC_INDIAN_FIELD_SEMANTICS", n=len(ev["numberFormat"]), source="numberFormatCases", split="all",
                        annotation="PROJECT_RULE (only the 8-character length is evidenced by the MEA 2017 table)",
                        limitations="The letter + 7 digits shape is a project rule, not evidence.", value=metrics.rate(sum(x["passed"] for x in ev["numberFormat"]), len(ev["numberFormat"]))))
    return out


# Tier B
def _group(rows: list[dict], key) -> dict[str, list[dict]]:
    g: dict[str, list[dict]] = defaultdict(list)
    for r in rows:
        g[key(r)].append(r)
    return dict(sorted(g.items()))


def aggregate_images(ev: dict) -> list[dict]:
    T = "MOCK_DOCUMENT_ROBUSTNESS"
    src = "DS-PROJECT-GENERATED (generated mock pages; three arbitrary templates)"
    ann = "RULE_DERIVED_NOT_HUMAN_REVIEWED"
    base_lim = ("Project-drawn mock pages with a SPECIMEN banner, not Indian layouts and not a third-party dataset. One OCR engine, one configuration. "
                "Generator-known truth. Small samples; intervals are wide. Not evidence of recognising real documents.")
    rows = ev["results"]
    doc = [r for r in rows if not r["malformed"]]
    proc = [r for r in doc if r["status"] == "PROCESSED"]
    bad = [r for r in rows if r["malformed"]]
    out: list[dict] = []
    E = lambda name, n, split, lim, value: out.append(envelope(name, T, n=n, source=src, split=split, annotation=ann, limitations=lim, value=value))  # noqa: E731

    E("processing_failure_rate", len(doc), "all", base_lim + " A failure is an unexpected exception during processing of a valid image.",
      metrics.rate(sum(r["status"] == "PROCESSING_FAILURE" for r in doc), len(doc)))
    E("malformed_input_clean_rejection", len(bad), "train", "Seven synthetic malformed inputs; every one must be rejected without a crash.",
      {**metrics.rate(sum(r["status"] == "REJECTED" for r in bad), len(bad)), "crashes": sum(r["status"] == "PROCESSING_FAILURE" for r in bad),
       "wronglyAccepted": sum(r["status"] == "ACCEPTED_BUT_EXPECTED_REJECTION" for r in bad), "rejectionCodes": dict(Counter(r.get("rejectionCode") for r in bad))})
    for split, grp in _group(doc, lambda r: r["split"]).items():
        p = [r for r in grp if r["status"] == "PROCESSED"]
        E("ocr_success_by_split", len(grp), split, base_lim + " Success = at least one OCR line returned.", {"split": split, **metrics.rate(sum(r["ocrSuccess"] for r in p), len(grp))})
    E("ocr_success_by_degradation", len(doc), "all", base_lim + " Variant 'clean' is the undegraded reference.",
      {v: metrics.rate(sum(bool(r.get("ocrSuccess")) for r in g), len(g)) for v, g in _group(doc, lambda r: r["variant"]).items()})
    E("text_localisation_mrz_region_found_by_degradation", len(doc), "all",
      base_lim + " 'Found' = two consecutive OCR lines with the MRZ alphabet, filler density and a leading P (characters unaltered).",
      {v: metrics.rate(sum(bool(r.get("mrzCandidateFound")) for r in g), len(g)) for v, g in _group(doc, lambda r: r["variant"]).items()})
    E("mrz_found_by_template_and_split", len(doc), "all", base_lim,
      {f"{r0['template']}/{r0['split']}": metrics.rate(sum(bool(r.get("mrzCandidateFound")) for r in g), len(g)) for r0, g in ((g[0], g) for g in _group(doc, lambda r: r["template"]).values())})

    found = [r for r in proc if r["mrzCandidateFound"]]
    E("mrz_both_lines_exact", len(proc), "all", base_lim + " Exact character equality of both OCR'd MRZ lines with the generator truth.",
      {v: metrics.rate(sum(all(r.get("mrzLineExact", [False, False])) for r in g), len(g)) for v, g in _group(proc, lambda r: r["variant"]).items()})
    mrz_edits = sum(sum(r["mrzLineCerEdits"]) for r in found)
    out.append(envelope("mrz_character_error_rate", T, n=len(found), source=src, split="all", annotation=ann,
                        limitations=base_lim + " Over samples where an MRZ pair was located; 88 reference characters per sample.",
                        value={"samples": len(found), "referenceChars": 88 * len(found), "edits": mrz_edits, "cer": (mrz_edits / (88 * len(found))) if found else None}))
    keys = ["documentNumber", "birthDate", "expiryDate", "optionalData", "composite"]
    cdg = {k: metrics.rate(sum(r["checkDigitGradeCorrect"][k] for r in found), len(found)) for k in keys}
    E("check_digit_grade_vs_truth", len(found), "all", base_lim + " A digit is graded correctly when VALID iff its characters equal the truth.", cdg)
    E("mrz_strict_all_checks_valid_by_degradation", len(proc), "all", base_lim,
      {v: metrics.rate(sum(r["mrzStrict"]["allChecksValid"] for r in g), len(g)) for v, g in _group(proc, lambda r: r["variant"]).items()})
    E("false_acceptance_incorrect_critical_fields", len(proc), "all",
      base_lim + " Headline safety figure: all five check digits VALID while passport number, birth or expiry differ from truth. Strict = no repair; repaired = after explicit repair proposals.",
      {"strict": metrics.rate(sum(r["mrzStrict"]["acceptedButWrong"] for r in proc), len(proc)),
       "withExplicitRepairs": metrics.rate(sum(r["mrzRepaired"]["acceptedButWrong"] for r in proc), len(proc))})
    rp = [r for r in proc if r["mrzRepaired"]["repairCount"] > 0]
    E("explicit_repairs_used", len(proc), "all", base_lim + " Any repaired reading is routed to MANUAL_REVIEW_REQUIRED by the decision policy.",
      {"samplesWithRepairs": len(rp), "ofWhichCriticalFieldsEqualTruth": sum(r["mrzRepaired"]["criticalFieldsEqualTruth"] for r in rp)})

    # fields (VIZ via the existing extractor)
    fl = "Values come from the EXISTING extractor (Phase 2) on OCR lines; its behaviour is not changed here."
    perf: dict[str, Any] = {}
    cer_pairs = []
    for f in img_eval.FIELDS:
        tp = sum(r["fields"][f]["exact"] for r in proc)
        ext = sum(r["fields"][f]["extracted"] for r in proc)
        edits = sum(r["fields"][f]["cerEdits"] or 0 for r in proc if r["fields"][f]["extracted"])
        chars = sum(r["fields"][f]["refChars"] for r in proc if r["fields"][f]["extracted"])
        perf[f] = {"exactMatch": metrics.rate(tp, len(proc)), "precision": metrics.rate(tp, ext), "recall": metrics.rate(tp, len(proc)),
                   "extractedButWrong": ext - tp, "missing": len(proc) - ext, "cer": (edits / chars) if chars else None, "cerRefChars": chars}
    E("field_exact_match_precision_recall_cer", len(proc), "all", base_lim + " " + fl + " Recall = exact / all samples (every page prints every field).", perf)
    dn = {f: {"extracted": sum(r["fields"][f]["extracted"] for r in proc),
              "extractedButWrong": sum(r["fields"][f]["extracted"] and not r["fields"][f]["exact"] for r in proc)} for f in img_eval.DATE_FIELDS}
    E("incorrect_normalisation_rate_dates", len(proc), "all", base_lim + " " + fl + " Dates are normalised to ISO by the existing extractor; 'wrong' = extracted but not equal to truth.",
      {f: {**v, **metrics.rate(v["extractedButWrong"], v["extracted"])} for f, v in dn.items()})
    E("missing_field_rate_by_template", len(proc), "all",
      base_lim + " " + fl + " Missing-field DETECTION cannot be scored here because every mock page prints every field; the Tier C fixtures test missing-field handling.",
      {t: {f: metrics.rate(sum(not r["fields"][f]["extracted"] for r in g), len(g)) for f in img_eval.FIELDS if any(not r["fields"][f]["extracted"] for r in g)}
       for t, g in _group(proc, lambda r: r["template"]).items()})
    cmpacc: dict[str, Any] = {}
    for f in ("passportNumber", "surname", "givenNames", "dateOfBirth", "dateOfExpiry", "sex", "nationality"):
        cmpacc[f] = metrics.rate(sum(r["comparison"][f]["correct"] for r in proc), len(proc))
    E("viz_mrz_comparison_accuracy_end_to_end", len(proc), "all",
      base_lim + " " + fl + " On the altered-number pages the expected status is DISAGREE; the existing extractor may return the MRZ value when it cannot associate the printed one, which hides the disagreement (see limitations).",
      cmpacc)
    tam = [r for r in proc if r["comparison"]["passportNumber"]["expectedDisagree"]]
    E("viz_mrz_disagreement_detection_on_altered_number_pages", len(tam), "all", base_lim + " " + fl,
      {"detected": metrics.rate(sum(r["comparison"]["passportNumber"]["status"] == "DISAGREE" for r in tam), len(tam)),
       "statuses": dict(Counter(r["comparison"]["passportNumber"]["status"] for r in tam))})

    # outcomes
    E("decision_outcomes_real_layout_unresolved", len(proc), "all", base_lim + " The layout is unresolved today, so manual review is the only possible non-recapture outcome by design.",
      dict(Counter(r["decisionReal"] for r in proc)))
    stub = Counter(r["decisionStub"] for r in proc)
    E("decision_outcomes_layout_stub", len(proc), "all",
      base_lim + " HARNESS_LAYOUT_STUB lets the other rules run; coverage/review/recapture here are properties of mock pages, not of real passports.",
      {"counts": dict(stub), "automaticProcessingCoverage": metrics.rate(stub["EXTRACTION_COMPLETE"], len(proc)),
       "manualReviewRate": metrics.rate(stub["MANUAL_REVIEW_REQUIRED"], len(proc)), "recaptureRate": metrics.rate(stub["RECAPTURE_REQUIRED"], len(proc))})

    # performance
    E("processing_time_ms_by_resolution", len(doc), "all", base_lim + " Wall time of analyse() on a loaded, shared workstation; indicative only.",
      {b: metrics.distribution([r["elapsedMs"] for r in g]) for b, g in _group(doc, lambda r: r["resolutionBucket"]).items()})
    E("processing_time_ms_by_degradation", len(doc), "all", base_lim,
      {v: metrics.distribution([r["elapsedMs"] for r in g]) for v, g in _group(doc, lambda r: r["variant"]).items()})

    # confidence
    corr = [r["fields"][f]["ocrConfidence"] for r in proc for f in img_eval.FIELDS if r["fields"][f]["extracted"] and r["fields"][f]["exact"]]
    wrong = [r["fields"][f]["ocrConfidence"] for r in proc for f in img_eval.FIELDS if r["fields"][f]["extracted"] and not r["fields"][f]["exact"]]
    E("raw_ocr_confidence_distribution_by_field_correctness", len(corr) + len(wrong), "all",
      base_lim + " Raw engine scores, NOT probabilities. Used only to show distributions; no threshold is derived or proposed.",
      {"exactMatch": metrics.distribution(corr), "extractedButWrong": metrics.distribution(wrong)})
    vs = Counter((r["fields"][f]["validation"], r["fields"][f]["exact"]) for r in proc for f in img_eval.FIELDS if r["fields"][f]["extracted"])
    E("validation_signal_vs_correctness", sum(vs.values()), "all", base_lim + " Existing validator status (format/check rules) crossed with exact correctness.",
      {f"{k[0]}|exact={k[1]}": v for k, v in sorted(vs.items(), key=str)})
    ms_ok = [s for r in found for s, ex in zip(r.get("mrzLineOcrScores", []), r["mrzLineExact"]) if ex]
    ms_bad = [s for r in found for s, ex in zip(r.get("mrzLineOcrScores", []), r["mrzLineExact"]) if not ex]
    E("mrz_line_ocr_score_distribution", len(ms_ok) + len(ms_bad), "all", base_lim + " Raw engine scores per MRZ line.", {"exactLines": metrics.distribution(ms_ok), "inexactLines": metrics.distribution(ms_bad)})
    out.append(envelope("calibration_metrics", T, n=0, source="n/a", split="calibration", annotation="n/a", limitations="The passport components emit no calibrated probabilities.",
                        value=metrics.calibration_gate(probabilities=[], outcomes=[], independent_ground_truth=False, evidence_tier=T, min_samples=None)))
    return out


# Phase 4.3 reconciliation
RECON_NOTE = ("Phase 4.3: VIZ and MRZ are extracted independently and reconciled per field; expectations are declared per scenario (not recorded from the code). "
              "Agreement is a consistency signal, never evidence of authenticity; a mismatch is not evidence of fraud.")


def recon_fixture_metrics(sm: dict, n: int) -> list[dict]:
    T, src = "TD3_CONFORMANCE", "DS-PROJECT-GENERATED / fixtures/td3/reconciliation_cases.json (synthetic OCR lines per project-drawn mock template)"
    lim = RECON_NOTE + " Deterministic fictitious fixtures; says nothing about real passports, real OCR noise or Indian layouts."
    E = lambda name, value, nn=n: envelope(name, T, n=nn, source=src, split="person/template: train, calibration, locked_test", annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED", limitations=lim, value=value)  # noqa: E731
    return [E("reconciliation_fixture_pass_rate", {"overall": sm["fixturePass"], "byFamily": sm["byFamily"], "bySplit": sm["bySplit"]}),
            E("reconciliation_outcome_confusion_expected_vs_got", sm["outcomeConfusionExpectedVsGot"]),
            E("reconciliation_altered_value_detection", sm["altered"], sm["altered"]["alteredSamples"]),
            E("reconciliation_false_mismatch_rate", sm["falseMismatchRate"], sm["falseMismatchRate"]["n"]),
            E("reconciliation_unresolved_mapping_rate_fields", sm["unresolvedMappingFields"], sm["unresolvedMappingFields"]["n"]),
            E("reconciliation_incomplete_rate_pages", sm["incompletePages"]),
            E("reconciliation_technical_failure_rate_pages", sm["technicalFailurePages"]),
            E("viz_extraction_exact_synthetic_lines", sm["vizExtractionExact"], sm["vizExtractionExact"]["n"]),
            E("mrz_field_extraction_exact", sm["mrzFieldExact"], sm["mrzFieldExact"]["n"]),
            E("reconciliation_invariant_violations", sm["invariantViolations"])]


def recon_image_metrics(si: dict, sd: dict) -> list[dict]:
    T, src = "MOCK_DOCUMENT_ROBUSTNESS", "DS-PROJECT-GENERATED (rendered SPECIMEN mock pages; three arbitrary templates)"
    lim = (RECON_NOTE + " Project-drawn mock pages, not Indian layouts. One OCR engine. The template-to-relation mapping is supplied by the test, not detected. "
           "Generator-known truth, small samples.")
    E = lambda name, nn, split, value, extra="": envelope(name, T, n=nn, source=src, split=split, annotation="RULE_DERIVED_NOT_HUMAN_REVIEWED", limitations=lim + extra, value=value)  # noqa: E731
    return [E("reconciliation_pages_clean_altered_and_consistent", si["pages"], "train/calibration/locked_test (by template)",
              {"processed": si["processed"], "pageResults": si["pageResults"], "perScenario": si["perScenario"]}, " Clean (undegraded) renders only."),
            E("reconciliation_altered_value_detection_pages", si["altered"]["alteredSamples"], "all", si["altered"], " Clean renders only."),
            E("reconciliation_false_mismatch_rate_pages", si["falseMismatchRate"]["n"], "all", si["falseMismatchRate"]),
            E("reconciliation_regression_original_8_altered_number_pages", si["regressionAlteredNumber"]["pages"], "all", si["regressionAlteredNumber"],
              " These pages are byte-identical (sha256) to the Phase 4.2 img-pNN-clean-viztamper pages; legacyExtractor* fields come from the unchanged Phase 2 extractor, for contrast."),
            E("viz_extraction_exact_pages", si["vizExtractionExact"]["n"], "all", {"overall": si["vizExtractionExact"], "byTemplate": si["vizExactByTemplate"]}, " Clean renders only; optimistic."),
            E("mrz_field_extraction_exact_pages", si["mrzFieldExact"]["n"], "all", {"fields": si["mrzFieldExact"], "mrzLocated": si["mrzLocated"]}, " Clean renders only."),
            E("reconciliation_unresolved_mapping_and_incomplete_pages", si["processed"], "all", {"unresolvedMappingFields": si["unresolvedMappingFields"], "incompletePages": si["incompletePages"]}),
            E("reconciliation_technical_failure_rate_image_pages", si["pages"], "all", si["technicalFailureRate"]),
            E("reconciliation_degraded_pages_phase42_corpus", sd["pages"], "all (Phase 4.2 pages: 9 degradations + 8 altered-number)",
              {k: v for k, v in sd.items() if k != "pages"}, " Safety figure: pagesReportedConsistentWithAWronglyReadValue."),
            E("reconciliation_raw_ocr_confidence_distribution", si["processed"], "all", si["rawOcrConfidence"], " Raw engine scores, not probabilities; no threshold derived.")]


def verified_layout_section() -> dict:
    return {"evidenceTier": "VERIFIED_INDIAN_LAYOUT", "n": 0, "metrics": [],
            "statement": "EMPTY. No verified Indian passport specimen exists in this project; no metric is reported for this tier."}


# report
def render_markdown(doc: dict) -> str:
    L = ["# Passport evaluation report", "", f"Generated {doc['run']['finishedUtc']}. Tiers are reported separately and never combined into one figure.", "",
         "## Run", "", f"* code version `{doc['run']['codeVersion']}`, catalogue `{doc['run']['catalogueVersion']}`, dataset `{doc['run']['datasetVersion']}`",
         f"* evaluation config: `{json.dumps(doc['run']['config'], sort_keys=True)}`", f"* authenticity assessed: **{doc['run']['authenticityAssessed']}**", ""]
    for tier in TIERS:
        sec = doc["tiers"].get(tier)
        L += [f"## {tier}", ""]
        if tier == "VERIFIED_INDIAN_LAYOUT" or not sec or not sec["metrics"]:
            L += [(sec or {}).get("statement", "Not run in this evaluation."), ""]
            continue
        L += [f"Samples: {sec['samples']}. " + sec.get("note", ""), "", "| metric | n | split | annotation | value |", "|---|---|---|---|---|"]
        for m in sec["metrics"]:
            v = json.dumps(m["value"], sort_keys=True)
            L.append(f"| {m['metric']} | {m['n']} | {m['split']} | {m['annotationStatus']} | `{v if len(v) < 700 else v[:700] + '...'}` |")
        L += ["", "Limitations (each metric row carries its own in the JSON): " + sec["metrics"][0]["limitations"], ""]
    L += ["## Integrity checks", "", "```", json.dumps(doc["integrity"], indent=1), "```", ""]
    return "\n".join(L)


def run(out_dir: Path, *, skip_images: bool, limit: int | None, threads: int) -> tuple[dict, int]:
    t0 = time.perf_counter()
    # inputs first: refuse to run on a broken corpus
    manifest_path = dbuild.MANIFEST
    if not manifest_path.exists():
        raise img_eval.EvaluationInputError("manifest missing: run `python -m modules.passport.datasets.build`")
    manifest = json.loads(manifest_path.read_text(encoding="utf8"))
    probs = registry.validate(registry.load())
    if probs:
        raise img_eval.EvaluationInputError("registry invalid: " + "; ".join(probs[:3]))
    cat_problems = catalogue.validate(catalogue.load())
    if cat_problems:
        raise img_eval.EvaluationInputError("passport catalogue invalid: " + "; ".join(cat_problems[:3]))

    t3 = td3_eval.evaluate_all()
    tiers: dict[str, Any] = {}
    allm = aggregate_td3(t3)
    for tier in ("TD3_CONFORMANCE", "SYNTHETIC_INDIAN_FIELD_SEMANTICS"):
        ms = [m for m in allm if m["evidenceTier"] == tier]
        tiers[tier] = {"samples": sum(1 for r in t3["results"] if r["tier"] == tier), "metrics": ms,
                       "note": "Deterministic fictitious fixtures; every fixture must pass."}
    img = None
    if skip_images:
        tiers["MOCK_DOCUMENT_ROBUSTNESS"] = {"samples": 0, "metrics": [], "statement": "SKIPPED (--skip-images). No image metric exists in this run."}
    else:
        img = img_eval.run(limit=limit, threads=threads)
        tiers["MOCK_DOCUMENT_ROBUSTNESS"] = {"samples": len(img["results"]), "metrics": aggregate_images(img),
                                             "note": "Project-generated mock pages; NOT Indian layouts and not third-party datasets."}
    rfix_cases = rec_cases.load_fixtures()["cases"]
    rfix = rec_eval.evaluate_fixtures(rfix_cases)
    rsum = rec_eval.summarise_fixtures(rfix, rfix_cases)
    tiers["TD3_CONFORMANCE"]["metrics"] += recon_fixture_metrics(rsum, len(rfix_cases))
    tiers["TD3_CONFORMANCE"]["reconciliationSamples"] = len(rfix_cases)
    rimg = rdeg = None
    if not skip_images:
        rimg = rec_eval.run_images(limit=limit, threads=threads)
        rdeg = rec_eval.run_phase42_pages(limit=limit, threads=threads)
        _, rann = rec_eval.load_image_inputs()
        _, dann = rec_eval.load_phase42_inputs()
        rsi, rsd = rec_eval.summarise_images(rimg["results"], rann), rec_eval.summarise_degraded(rdeg["results"], dann)
        tiers["MOCK_DOCUMENT_ROBUSTNESS"]["metrics"] += recon_image_metrics(rsi, rsd)
        tiers["MOCK_DOCUMENT_ROBUSTNESS"]["reconciliationSamples"] = len(rimg["results"]) + len(rdeg["results"])
        recon_violations = sum(sum(x["invariantViolations"].values()) for x in (rsi, rsd))
    else:
        recon_violations = 0
    recon_violations += sum(rsum["invariantViolations"].values())
    tiers["VERIFIED_INDIAN_LAYOUT"] = verified_layout_section()
    tiers = {t: tiers[t] for t in TIERS}      # canonical order in every report

    failing = [r["id"] for r in t3["results"] if not r["passed"]]
    recon_failing = [r["id"] for r in rfix if not r["passed"]]
    doc = {"schema": "passport-evaluation-results/1",
           "run": {"finishedUtc": datetime.now(timezone.utc).isoformat(timespec="seconds"), "codeVersion": code_version(),
                   "catalogueVersion": catalogue.load()["catalogueVersion"], "datasetVersion": manifest["datasetVersion"],
                   "python": platform.python_version(), "authenticityAssessed": False, "durationSeconds": round(time.perf_counter() - t0, 1),
                   "config": {"today": td3_cases.TODAY, "skipImages": skip_images, "limit": limit, "ocrEngine": (img or {}).get("engine"), "hint": img_eval.HINT,
                              "layoutStub": img_eval.STUB}},
           "tiers": tiers,
           "integrity": {"fixtureFailures": failing, "reconciliationFixtureFailures": recon_failing, "reconciliationInvariantViolations": recon_violations, "tdInvariants": t3["invariants"],
                         "datasetsImported": {d["id"]: d["importedImages"] for d in registry.load()["datasets"]},
                         "verifiedIndianLayoutSamples": manifest["verifiedIndianLayoutSamples"],
                         "lockedTestUsedForTuning": False},
           "perSample": {"deterministic": t3["results"], "images": (img or {}).get("results", []),
                         "reconciliation": {"fixtures": rfix, "images": (rimg or {}).get("results", []), "phase42Pages": (rdeg or {}).get("results", [])}}}
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "evaluation_results.json").write_text(json.dumps(doc, indent=1), encoding="utf8")
    (out_dir / "evaluation_report.md").write_text(render_markdown(doc), encoding="utf8")
    return doc, (1 if failing or recon_failing or recon_violations or any(t3["invariants"][k] for k in ("validityGainedWithoutListedRepair", "repairMadeKnownInvalidRecordValid", "unresolvedComparisonBecameResolved", "strictParsesWithRepairs")) else 0)


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--skip-images", action="store_true")
    ap.add_argument("--limit", type=int, default=None)
    ap.add_argument("--threads", type=int, default=4)
    ap.add_argument("--out", type=Path, default=DEFAULT_OUT)
    a = ap.parse_args(argv)
    try:
        doc, code = run(a.out, skip_images=a.skip_images, limit=a.limit, threads=a.threads)
    except img_eval.EvaluationInputError as exc:
        print(f"REFUSED: {exc}", file=sys.stderr)
        return 2
    print(f"wrote {a.out / 'evaluation_results.json'} and evaluation_report.md; fixture failures: {len(doc['integrity']['fixtureFailures'])}")
    return code


if __name__ == "__main__":
    raise SystemExit(main())
