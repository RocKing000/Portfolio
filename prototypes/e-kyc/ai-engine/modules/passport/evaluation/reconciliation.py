"""Phase 4.3 evaluation of independent VIZ/MRZ extraction and reconciliation.  Two separate evidence tiers, never combined:

  * deterministic fixtures (synthetic OCR lines per project-drawn mock template)  -> TD3_CONFORMANCE
  * rendered SPECIMEN mock pages read by the real OCR engine                       -> MOCK_DOCUMENT_ROBUSTNESS

Reports hold statuses, outcomes, counts and timings only: never printed values, MRZ lines or identifiers.
"""
from __future__ import annotations

import io
import json
import time
from collections import Counter, defaultdict
from datetime import date
from typing import Any, Optional

from modules.catalogue import load_catalogue
from modules.field_extraction.extractors import extract_passport
from modules.field_extraction.text import Lines
from modules.image_preprocessing.preprocess import ImageRejected
from modules.ocr.engines import RapidOcrEngine, check_rapidocr_models
from modules.ocr.pipeline import SideInput, _all_aliases, analyse

from .. import mrz_source, reconciliation as R, viz as V
from ..datasets import recon_build, recon_cases as rc, td3_cases
from . import metrics
from .images import EvaluationInputError, _Capturing

TODAY = date.fromisoformat(td3_cases.TODAY)


# shared scoring
def _mrz_slice(mrz: Optional[dict]) -> dict[str, str]:
    """Expected MRZ-side values by direct position slicing (independent of the parser)."""
    if not mrz or len(mrz["line1"]) != 44 or len(mrz["line2"]) != 44:
        return {}
    l1, l2 = mrz["line1"], mrz["line2"]
    given_raw = l1[5:].split("<<", 1)
    return {"passportNumber": l2[0:9].replace("<", ""), "dateOfBirth": l2[13:19], "dateOfExpiry": l2[21:27], "sex": l2[20], "nationality": l2[10:13],
            "surname": " ".join(p for p in given_raw[0].split("<") if p)}


def score_page(case: dict, rec: R.Reconciliation, viz_res: Optional[V.VizResult], src: Optional[mrz_source.MrzSource]) -> dict[str, Any]:
    """Compare one reconciliation with the scenario's declared expectation.  No values leave this function except booleans and codes."""
    e = case["expect"]
    got = {f: x.outcome for f, x in rec.fields.items()}
    mismatched = [f for f, o in e["outcomes"].items() if got.get(f) != o]
    problems: list[str] = [f"outcome:{f}" for f in mismatched]
    if rec.result != e["reconciliation"]:
        problems.append("result")
    problems += [f"reason:{x}" for x in e["reasonsInclude"] if x not in rec.reasons]
    if viz_res is not None:
        problems += [f"vizStatus:{f}" for f, s in e["vizStatus"].items() if viz_res.fields[f].status != s]
    problems += [f"qualifier:{f}" for f, q in e["qualifiers"].items() if rec.fields[f].qualifier != q]
    inv = {
        # a field the VIZ did not read must have no VIZ value, even though the MRZ holds one (no filling from the other source)
        "vizFilledFromMrz": [f for f in e["vizValueNone"] if rec.fields[f].viz_value is not None],
        "mrzFilledFromViz": [f for f in e["mrzValueNone"] if rec.fields[f].mrz_value is not None],
        # a representation that differs by construction must never be reported as agreement
        "contradictionHidden": [f for f in e["contradiction"] if got.get(f) == R.MATCH],
        # the VIZ value in the record is exactly what the VIZ extractor read: reconciliation never rewrites it
        "vizValueRewritten": [f for f, x in rec.fields.items() if viz_res is not None and x.viz_value != viz_res.fields[f].value],
        "missingTreatedAsAgreement": [f for f, x in rec.fields.items() if x.required and x.outcome == R.MATCH and (x.viz_value is None or x.mrz_value in (None, ""))],
    }
    if rec.result == R.CONSISTENT and e["contradiction"]:
        inv["contradictionHidden"] = sorted(set(inv["contradictionHidden"]) | set(e["contradiction"]))
    return {"outcomes": got, "result": rec.result, "problems": problems, "passed": not problems and not any(inv.values()),
            "invariantViolations": {k: v for k, v in inv.items() if v}}


# Tier A: deterministic fixtures
def evaluate_fixture(case: dict) -> dict[str, Any]:
    lines = rc.synthetic_lines(case["viz"], case["mrz"], case["template"])
    v = V.extract_viz(lines, relation=case["relation"])
    s = mrz_source.extract_mrz(lines, TODAY)
    r = R.reconcile(v, s, technical_failure=case["technical"])
    out = {"id": case["id"], "scenario": case["scenario"], "family": case["family"], "split": case["split"], "template": case["template"],
           **score_page(case, r, None if case["technical"] else v, s)}
    # extraction accuracy of each representation on its own
    printed = case["viz"]
    out["vizReads"] = {f: {"printed": bool(printed.get(f)), "status": v.fields[f].status, "exact": v.fields[f].value == printed.get(f), "confidence": v.fields[f].confidence}
                       for f in V.VIZ_FIELDS}
    sl = _mrz_slice(case["mrz"])
    out["mrzReads"] = {f: (r.fields[f].mrz_value == sl[f]) for f in sl if f in r.fields and s.result.parsed}
    out["mrzParsed"] = s.result.parsed
    return out


def evaluate_fixtures(cases: Optional[list[dict]] = None) -> list[dict]:
    return [evaluate_fixture(c) for c in (cases if cases is not None else rc.load_fixtures()["cases"])]


# Tier B: rendered pages
def load_image_inputs() -> tuple[list[dict], dict]:
    if not recon_build.MANIFEST.exists() or not recon_build.ANNOTATIONS.exists():
        raise EvaluationInputError("reconciliation manifest missing: run `python -m modules.passport.datasets.recon_build`")
    manifest = json.loads(recon_build.MANIFEST.read_text("utf8"))
    from ..datasets import registry, validate
    problems = validate.validate_corpus(manifest["samples"]) + registry.validate(registry.load())
    if problems:
        raise EvaluationInputError("reconciliation manifest invalid: " + "; ".join(problems[:5]))
    ann = json.loads(recon_build.ANNOTATIONS.read_text("utf8"))["annotations"]
    for r in manifest["samples"]:
        p = recon_build.IMAGE_DIR / f"{r['sampleId']}.jpg"
        if not p.is_file():
            raise EvaluationInputError(f"image missing for {r['sampleId']}")
        if recon_build.sha(p.read_bytes()) != r["sha256"]:
            raise EvaluationInputError(f"image checksum mismatch for {r['sampleId']}")
        if r["sampleId"] not in ann:
            raise EvaluationInputError(f"annotation missing for {r['sampleId']}")
    return manifest["samples"], ann


def evaluate_page(row: dict, a: dict, engine, cat, image_dir=None) -> dict[str, Any]:
    raw = ((image_dir or recon_build.IMAGE_DIR) / f"{row['sampleId']}.jpg").read_bytes()
    case = {"expect": a["expect"], "technical": None}
    base = {"sampleId": row["sampleId"], "scenario": a["scenario"], "split": row["split"], "template": row["templateId"], "regressionOf": a.get("regressionOf")}
    cap = _Capturing(engine)
    t0 = time.perf_counter()
    try:
        analyse([SideInput("FRONT", raw)], cap, cat, hint="PASSPORT", today=TODAY)
    except ImageRejected as exc:
        return {**base, "status": "REJECTED", "result": R.ERROR, "rejectionCode": getattr(exc, "code", "IMAGE_REJECTED"), "elapsedMs": round((time.perf_counter() - t0) * 1000)}
    except Exception as exc:  # noqa: BLE001
        r = R.reconcile(V.VizResult({}, "", 0), mrz_source.extract_mrz([]), technical_failure=type(exc).__name__)
        return {**base, "status": "PROCESSING_FAILURE", "result": r.result, "errorClass": type(exc).__name__, "elapsedMs": round((time.perf_counter() - t0) * 1000)}
    lines = cap.last.lines if cap.last else []
    v = V.extract_viz(lines, relation=a["relation"])
    s = mrz_source.extract_mrz(lines, TODAY)
    r = R.reconcile(v, s)
    spec = cat.documents["PASSPORT"]
    legacy = extract_passport(Lines(lines, _all_aliases(spec)), spec).fields.get("passportNumber")      # the EXISTING extractor, for contrast only
    printed = a["viz"]
    return {**base, "status": "PROCESSED", "elapsedMs": round((time.perf_counter() - t0) * 1000), "ocrLineCount": len(lines), **score_page(case, r, v, s),
            "legacyPassportNumberSource": legacy.source if legacy else None, "legacyPassportNumberEqualsPrinted": bool(legacy and legacy.value == printed["passportNumber"]),
            "vizReads": {f: {"printed": bool(printed.get(f)), "status": v.fields[f].status, "exact": v.fields[f].value == printed.get(f), "confidence": v.fields[f].confidence}
                         for f in V.VIZ_FIELDS},
            "mrzLocated": s.located, "mrzParsed": s.result.parsed, "mrzChecks": dict(s.result.checks), "mrzRepairProposed": s.repair_proposed,
            "mrzReads": {f: (r.fields[f].mrz_value == _mrz_slice(a["mrz"])[f]) for f in _mrz_slice(a["mrz"]) if f in r.fields and s.result.parsed},
            "mrzConfidence": s.confidence}


def load_phase42_inputs() -> tuple[list[dict], dict]:
    """The 80 Phase 4.2 mock pages (all nine degradations + the 8 altered-number pages) as reconciliation inputs.  Expectation = the ideal reading:
    every cross-checked field MATCH, except the altered number (MISMATCH)."""
    from ..datasets import build as dbuild
    manifest = json.loads(dbuild.MANIFEST.read_text("utf8"))["samples"]
    pann = json.loads(dbuild.ANNOTATIONS.read_text("utf8"))["annotations"]
    rows, ann = [], {}
    for r in manifest:
        if r["evidenceTier"] != "MOCK_DOCUMENT_ROBUSTNESS" or r["captureType"] == "MALFORMED_BYTES":
            continue
        p = dbuild.IMAGE_DIR / f"{r['sampleId']}.jpg"
        if not p.is_file() or dbuild.sha(p.read_bytes()) != r["sha256"]:
            raise EvaluationInputError(f"Phase 4.2 image missing or changed: {r['sampleId']}")
        a = pann[r["sampleId"]]
        tampered = a.get("tamper") == "number"
        outcomes = {**{f: R.MATCH for f in rc.REQUIRED}, **{f: R.NO_MRZ_COUNTERPART for f in rc.VIZ_ONLY}}
        if tampered:
            outcomes["passportNumber"] = R.MISMATCH
        variant = "viz-altered-number" if tampered else r["captureType"].replace("GENERATED_PAGE_", "").lower()
        ann[r["sampleId"]] = {"scenario": variant, "viz": a["viz"], "mrz": a["mrz"], "relation": rc.RELATION_FOR_TEMPLATE[r["templateId"]], "regressionOf": None,
                              "expect": {"outcomes": outcomes, "reconciliation": R.REVIEW_REQUIRED if tampered else R.CONSISTENT, "vizStatus": {}, "reasonsInclude": [],
                                         "qualifiers": {}, "vizValueNone": [], "mrzValueNone": [], "contradiction": ["passportNumber"] if tampered else []}}
        rows.append(r)
    return rows, ann


def run_phase42_pages(limit: Optional[int] = None, threads: int = 4) -> dict:
    from ..datasets import build as dbuild
    rows, ann = load_phase42_inputs()
    if limit:
        rows = rows[:limit]
    if [k for k, ok in check_rapidocr_models().items() if not ok]:
        raise EvaluationInputError("OCR model files missing; image tier cannot run")
    engine = RapidOcrEngine(threads=threads, pool_size=1)
    engine.initialise()
    if not engine.ready:
        raise EvaluationInputError("OCR engine did not become ready")
    cat = load_catalogue()
    return {"engine": {"name": engine.name, "model": engine.model, "threads": threads},
            "results": [evaluate_page(r, ann[r["sampleId"]], engine, cat, dbuild.IMAGE_DIR) for r in rows]}


def summarise_degraded(res: list[dict], ann: dict) -> dict:
    """Degraded pages (OCR noise): the question is what happens when reads are WRONG.  The safety figure is a page reported CONSISTENT although a
    value it relied on was read wrongly."""
    exp = lambda r: ann[r["sampleId"]]["expect"]  # noqa: E731
    proc = [r for r in res if r["status"] == "PROCESSED"]
    wrong_consistent = [r for r in proc if r["result"] == R.CONSISTENT and (any(not x["exact"] for f, x in r["vizReads"].items() if x["printed"] and f in rc.REQUIRED)
                                                                              or not all(r["mrzReads"].values()))]
    normal = [r for r in proc if not exp(r)["contradiction"]]
    per_variant = {v: {"n": len(g), "pageResults": dict(Counter(r["result"] for r in g)),
                       "falseMismatchFields": sum(1 for r in g for f, o in r["outcomes"].items() if o == R.MISMATCH),
                       "vizExact": metrics.rate(sum(x["exact"] for r in g for x in r["vizReads"].values() if x["printed"]), sum(1 for r in g for x in r["vizReads"].values() if x["printed"]))}
                   for v, g in sorted(_group(proc, lambda r: r["scenario"]).items())}
    alt = [r for r in proc if r.get("regressionOf") is None and exp(r)["contradiction"]]
    return {"pages": len(res), "processed": len(proc), "technicalFailures": sum(r["status"] != "PROCESSED" for r in res),
            "pageResults": dict(Counter(r["result"] for r in proc)), "perVariant": per_variant,
            "pagesReportedConsistentWithAWronglyReadValue": metrics.rate(len(wrong_consistent), len([r for r in proc if r["result"] == R.CONSISTENT])),
            "falseMismatchFieldsOnUnalteredPages": metrics.rate(sum(1 for r in normal for o in r["outcomes"].values() if o == R.MISMATCH), sum(len(r["outcomes"]) for r in normal)),
            "alteredNumber": _altered_stats(proc, exp),
            "alteredNumberPassportNumberOutcomes": dict(Counter(r["outcomes"].get("passportNumber") for r in alt)),
            "invariantViolations": {k: sum(1 for r in proc if r["invariantViolations"].get(k)) for k in
                                    ("vizFilledFromMrz", "mrzFilledFromViz", "contradictionHidden", "vizValueRewritten", "missingTreatedAsAgreement")}}


def run_images(limit: Optional[int] = None, threads: int = 4) -> dict:
    rows, ann = load_image_inputs()
    if limit:
        rows = rows[:limit]
    if [k for k, ok in check_rapidocr_models().items() if not ok]:
        raise EvaluationInputError("OCR model files missing; image tier cannot run")
    engine = RapidOcrEngine(threads=threads, pool_size=1)
    engine.initialise()
    if not engine.ready:
        raise EvaluationInputError("OCR engine did not become ready")
    cat = load_catalogue()
    return {"engine": {"name": engine.name, "model": engine.model, "threads": threads}, "results": [evaluate_page(r, ann[r["sampleId"]], engine, cat) for r in rows]}


# aggregation
ALTERED_FAMILIES = ("viz-altered", "mrz-altered", "both-altered", "regression-altered-number")


def _altered_stats(results: list[dict], expect_of) -> dict:
    """Pages whose two representations differ by construction.  detected = MISMATCH on the altered field; routed_to_review = flagged for a human
    some other way (ambiguous / unresolved / incomplete / review); incorrectly_consistent = the PAGE came out RECONCILIATION_CONSISTENT."""
    alt = [r for r in results if expect_of(r)["contradiction"]]
    detected = missed = routed = wrongly_consistent = 0
    for r in alt:
        flds = expect_of(r)["contradiction"]
        outs = [r["outcomes"].get(f) for f in flds] if r.get("outcomes") else []
        if r.get("status") not in (None, "PROCESSED"):
            routed += 1          # a processing failure is not a contradiction finding; counted separately as routed-to-human
            continue
        if all(o == R.MISMATCH for o in outs):
            detected += 1
        elif any(o == R.MATCH for o in outs):
            missed += 1
        else:
            routed += 1
        if r["result"] == R.CONSISTENT:
            wrongly_consistent += 1
    return {"alteredSamples": len(alt), "detectedAsMismatch": detected, "notMismatchButFlaggedForHumans": routed, "reportedAsMatchOnAlteredField": missed,
            "pageIncorrectlyReportedConsistent": wrongly_consistent}


def summarise_fixtures(res: list[dict], cases: list[dict]) -> dict:
    by_id = {c["id"]: c for c in cases}
    exp = lambda r: by_id[r["id"]]["expect"]  # noqa: E731
    total = len(res)
    fam: dict[str, list[bool]] = defaultdict(list)
    spl: dict[str, list[bool]] = defaultdict(list)
    for r in res:
        fam[r["family"]].append(r["passed"])
        spl[r["split"]].append(r["passed"])
    confusion: dict[str, Counter] = defaultdict(Counter)
    for r in res:
        for f, want in exp(r)["outcomes"].items():
            confusion[want][r["outcomes"].get(f)] += 1
    non_contradiction = [(r, f, want) for r in res for f, want in exp(r)["outcomes"].items() if f not in exp(r)["contradiction"] and want != R.NO_MRZ_COUNTERPART]
    false_mismatch = sum(1 for r, f, want in non_contradiction if r["outcomes"].get(f) == R.MISMATCH and want != R.MISMATCH)
    viz_n = viz_ok = 0
    for r in res:
        for f, x in r["vizReads"].items():
            st = exp(r)["vizStatus"].get(f, "READ")
            if x["printed"] and st == "READ" and f not in exp(r)["vizValueNone"]:
                viz_n += 1
                viz_ok += bool(x["exact"])
    mrz_n = sum(len(r["mrzReads"]) for r in res)
    mrz_ok = sum(sum(r["mrzReads"].values()) for r in res)
    results_count = Counter(r["result"] for r in res if not by_id[r["id"]]["technical"])
    return {
        "fixturePass": metrics.rate(sum(r["passed"] for r in res), total),
        "byFamily": {k: metrics.rate(sum(v), len(v)) for k, v in sorted(fam.items())},
        "bySplit": {k: metrics.rate(sum(v), len(v)) for k, v in sorted(spl.items())},
        "outcomeConfusionExpectedVsGot": {k: dict(v) for k, v in sorted(confusion.items())},
        "altered": _altered_stats(res, exp),
        "falseMismatchRate": metrics.rate(false_mismatch, len(non_contradiction)),
        "unresolvedMappingFields": metrics.rate(sum(1 for r in res for o in r["outcomes"].values() if o == R.UNRESOLVED_MAPPING), sum(len(r["outcomes"]) for r in res)),
        "incompletePages": metrics.rate(sum(1 for r in res if r["result"] == R.INCOMPLETE), total),
        "technicalFailurePages": metrics.rate(sum(1 for r in res if r["result"] == R.ERROR), total),
        "pageResults": dict(Counter(r["result"] for r in res)),
        "vizExtractionExact": metrics.rate(viz_ok, viz_n),
        "mrzFieldExact": metrics.rate(mrz_ok, mrz_n),
        "invariantViolations": {k: sum(1 for r in res if r["invariantViolations"].get(k)) for k in
                                ("vizFilledFromMrz", "mrzFilledFromViz", "contradictionHidden", "vizValueRewritten", "missingTreatedAsAgreement")},
        "_consistentPages": results_count.get(R.CONSISTENT, 0),
    }


def summarise_images(res: list[dict], ann: dict) -> dict:
    exp = lambda r: ann[r["sampleId"]]["expect"]  # noqa: E731
    proc = [r for r in res if r["status"] == "PROCESSED"]
    per_scn: dict[str, dict] = {}
    for scn, grp in sorted(_group(proc, lambda r: r["scenario"]).items()):
        per_scn[scn] = {"n": len(grp), "pass": sum(r["passed"] for r in grp), "pageResults": dict(Counter(r["result"] for r in grp)),
                        "outcomes": {f: dict(Counter(r["outcomes"].get(f) for r in grp)) for f in sorted({f for r in grp for f in exp(r)["outcomes"] if exp(r)["outcomes"][f] != R.MATCH
                                                                                                        and exp(r)["outcomes"][f] != R.NO_MRZ_COUNTERPART})}}
    regression = [r for r in proc if r.get("regressionOf")]
    viz_n = sum(1 for r in proc for f, x in r["vizReads"].items() if x["printed"])
    viz_ok = sum(1 for r in proc for f, x in r["vizReads"].items() if x["printed"] and x["exact"])
    non_alt = [(r, f, w) for r in proc for f, w in exp(r)["outcomes"].items() if f not in exp(r)["contradiction"] and w != R.NO_MRZ_COUNTERPART]
    mrz_n = sum(len(r["mrzReads"]) for r in proc)
    return {
        "pages": len(res), "processed": len(proc), "processingFailures": sum(r["status"] == "PROCESSING_FAILURE" for r in res), "rejected": sum(r["status"] == "REJECTED" for r in res),
        "technicalFailureRate": metrics.rate(sum(r["status"] != "PROCESSED" for r in res), len(res)),
        "pageResults": dict(Counter(r["result"] for r in proc)),
        "altered": _altered_stats(proc, exp),
        "falseMismatchRate": metrics.rate(sum(1 for r, f, w in non_alt if r["outcomes"].get(f) == R.MISMATCH), len(non_alt)),
        "unresolvedMappingFields": metrics.rate(sum(1 for r in proc for o in r["outcomes"].values() if o == R.UNRESOLVED_MAPPING), sum(len(r["outcomes"]) for r in proc)),
        "incompletePages": metrics.rate(sum(r["result"] == R.INCOMPLETE for r in proc), len(proc)),
        "vizExtractionExact": metrics.rate(viz_ok, viz_n),
        "vizExactByTemplate": {t: metrics.rate(sum(x["exact"] for r in g for x in r["vizReads"].values() if x["printed"]), sum(1 for r in g for x in r["vizReads"].values() if x["printed"]))
                               for t, g in sorted(_group(proc, lambda r: r["template"]).items())},
        "mrzFieldExact": metrics.rate(sum(sum(r["mrzReads"].values()) for r in proc), mrz_n),
        "mrzLocated": metrics.rate(sum(r["mrzLocated"] for r in proc), len(proc)),
        "perScenario": per_scn,
        "regressionAlteredNumber": {
            "pages": len(regression), "passportNumberOutcomes": dict(Counter(r["outcomes"].get("passportNumber") for r in regression)),
            "detectedAsMismatch": sum(r["outcomes"].get("passportNumber") == R.MISMATCH for r in regression),
            "reportedAsMatch": sum(r["outcomes"].get("passportNumber") == R.MATCH for r in regression),
            "pageReportedConsistent": sum(r["result"] == R.CONSISTENT for r in regression),
            "legacyExtractorSourceOfPassportNumber": dict(Counter(r["legacyPassportNumberSource"] for r in regression)),
            "legacyExtractorReturnedPrintedValue": sum(r["legacyPassportNumberEqualsPrinted"] for r in regression)},
        "rawOcrConfidence": {"vizExact": metrics.distribution([x["confidence"] for r in proc for x in r["vizReads"].values() if x["printed"] and x["exact"] and x["confidence"] is not None]),
                             "vizNotExact": metrics.distribution([x["confidence"] for r in proc for x in r["vizReads"].values() if x["printed"] and not x["exact"] and x["confidence"] is not None])},
        "elapsedMs": metrics.distribution([r["elapsedMs"] for r in res]),
        "invariantViolations": {k: sum(1 for r in proc if r["invariantViolations"].get(k)) for k in
                                ("vizFilledFromMrz", "mrzFilledFromViz", "contradictionHidden", "vizValueRewritten", "missingTreatedAsAgreement")},
    }


def _group(rows: list[dict], key) -> dict[str, list[dict]]:
    g: dict[str, list[dict]] = defaultdict(list)
    for r in rows:
        g[key(r)].append(r)
    return g
