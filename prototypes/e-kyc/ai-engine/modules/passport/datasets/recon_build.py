"""Tier B reconciliation corpus: the Phase 4.2 mock pages re-rendered with VIZ-only, MRZ-only and both-sides alterations.

    cd ai-engine && .venv\\Scripts\\python.exe -m modules.passport.datasets.recon_build [--no-images]

Separate manifest and image directory from the Phase 4.2 corpus, so the Phase 4.2 counts and results are untouched.  Pages are the
project-drawn SPECIMEN mock pages (three arbitrary templates), NOT Indian layouts.  The `viz-altered-passportNumber` pages are
byte-identical to the 8 Phase 4.2 `*-clean-viztamper` pages (checked by sha256) and are the regression cases for the original finding.
"""
from __future__ import annotations

import argparse
import json
from dataclasses import replace
from pathlib import Path

from . import images, recon_cases as rc, registry, td3_cases, validate
from .build import IMAGE_DIR as MAIN_IMAGE_DIR, LIMIT_IMG, MANIFEST as MAIN_MANIFEST, sha

HERE = Path(__file__).resolve().parent
MANIFEST = HERE / "reconciliation_manifest.json"
ANNOTATIONS = HERE / "reconciliation_annotations.json"
IMAGE_DIR = MAIN_IMAGE_DIR.parent / "recon_images"
IMAGE_SCENARIOS = ("consistent", "viz-altered-passportNumber", "viz-altered-surname", "viz-altered-dateOfBirth", "mrz-altered-passportNumber",
                   "mrz-altered-surname", "mrz-altered-dateOfBirth", "both-altered-same-number", "both-altered-different-number")


def _rec(i: int) -> rc.Rec:
    s, g, n, d, x, e, _ = images.IMG_PERSONS[i]
    return rc.Rec(s, g, n, d, x, e, "19")


def build(with_images: bool = True) -> dict:
    by_id = {s.id: s for s in rc.scenarios()}
    rows, ann = [], {}
    if with_images:
        IMAGE_DIR.mkdir(parents=True, exist_ok=True)
    main_sha = {r["sampleId"]: r["sha256"] for r in json.loads(MAIN_MANIFEST.read_text("utf8"))["samples"] if "sha256" in r} if MAIN_MANIFEST.exists() else {}
    for i, p in enumerate(images.IMG_PERSONS):
        tpl = p[6]
        for sid_s in IMAGE_SCENARIOS:
            sc = by_id[sid_s]
            m = rc.materialise(sc, _rec(i))
            t = {"template": tpl, "viz": m["viz"], "mrz": m["mrz"], "tamper": sid_s}
            data = images.image_bytes(t, "clean")
            sid = f"rimg-p{i:02d}-{sid_s}"
            if with_images:
                (IMAGE_DIR / f"{sid}.jpg").write_bytes(data)
            regression_of = f"img-p{i:02d}-clean-viztamper" if sid_s == "viz-altered-passportNumber" else None
            ann[sid] = {"scenario": sid_s, "viz": m["viz"], "mrz": m["mrz"], "expect": m["expect"], "relation": rc.RELATION_FOR_TEMPLATE[tpl], "regressionOf": regression_of}
            rows.append({"sampleId": sid, "datasetId": "DS-PROJECT-GENERATED", "sourceRef": f"datasets/passport_eval/recon_images/{sid}.jpg",
                         "evidenceTier": "MOCK_DOCUMENT_ROBUSTNESS", "category": "MOCK", "licenceStatus": "PROJECT_GENERATED", "passportProfile": None,
                         "templateId": tpl, "personSeed": f"IMG{i:02d}", "captureType": "GENERATED_PAGE_CLEAN", "degradations": [f"scenario:{sid_s}"],
                         "expected": {"annotationFile": "reconciliation_annotations.json", "key": sid}, "reviewStatus": "RULE_DERIVED_NOT_HUMAN_REVIEWED",
                         "split": images.TEMPLATES[tpl], "processingStatus": "READY", "limitations": LIMIT_IMG, "visual": True, "specimenMarking": True,
                         "indianSpecimenClaim": False, "imageBytes": len(data), "sha256": sha(data), "regressionOf": regression_of})
            if regression_of and main_sha.get(regression_of) and main_sha[regression_of] != sha(data):
                raise SystemExit(f"{sid} is not byte-identical to {regression_of}: the regression link is broken")
    problems = validate.validate_corpus(rows) + registry.validate(registry.load())
    if not with_images:
        return {"rows": len(rows), "problems": problems, "note": "manifest NOT written (--no-images)"}
    doc = {"schema": "passport-reconciliation-manifest/1", "datasetVersion": sha(json.dumps(rows, sort_keys=True).encode())[:16], "registry": "registry.json", "samples": rows}
    MANIFEST.write_text(json.dumps(doc, indent=1), encoding="utf8")
    ANNOTATIONS.write_text(json.dumps({"schema": "passport-reconciliation-annotations/1", "note": "Fictitious values only. Scenario-declared expectations (ideal OCR).",
                                       "annotations": ann}, indent=1), encoding="utf8")
    return {"rows": len(rows), "problems": problems, "datasetVersion": doc["datasetVersion"]}


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--no-images", action="store_true")
    print(json.dumps(build(not ap.parse_args().no_images), indent=1))
