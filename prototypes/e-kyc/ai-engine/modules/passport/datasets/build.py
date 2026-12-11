"""Build the evaluation corpus: fixtures (Tier A/C), images (Tier B), annotations and the manifest.  Deterministic.

    cd ai-engine && .venv\\Scripts\\python.exe -m modules.passport.datasets.build [--no-images]
"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path

from . import images, registry, td3_cases, validate

HERE = Path(__file__).resolve().parent
MANIFEST = HERE / "manifest.json"
ANNOTATIONS = HERE / "image_annotations.json"
IMAGE_DIR = Path(__file__).resolve().parents[3] / "datasets" / "passport_eval" / "images"   # outside the applicant evidence store
LIMIT_TD3 = ("Fictitious text record. Rules are ICAO-derived; says nothing about real passports, OCR or layouts. Expected results are rule-derived, "
             "not human-annotated.")
LIMIT_SEM = ("Fictitious field semantics from MEA 2017 field table and ICAO rules. No layout, geometry or specimen is represented. "
             "Rule-derived expectations, not human annotation.")
LIMIT_IMG = ("Project-drawn mock page with a SPECIMEN banner; one of three arbitrary templates; NOT an Indian layout and not a third-party dataset. "
             "Truth is the generator's own input, not a human annotation.")


def sha(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def build(with_images: bool = True) -> dict:
    doc = td3_cases.write_fixtures()
    rows: list[dict] = []
    for c in doc["cases"]:
        sem = c["tier"] == "SYNTHETIC_INDIAN_FIELD_SEMANTICS"
        rows.append({"sampleId": c["id"], "datasetId": "DS-PROJECT-GENERATED", "sourceRef": f"modules/passport/tests/fixtures/td3/cases.json#{c['id']}",
                     "evidenceTier": c["tier"], "category": "SYNTHETIC", "licenceStatus": "PROJECT_GENERATED", "passportProfile": None,
                     "templateId": None, "personSeed": c["personSeed"], "captureType": "TEXT_RECORD", "degradations": [],
                     "expected": {"fixtureCase": c["id"], "family": c["family"], "keys": sorted(c["expect"].keys())},
                     "reviewStatus": "RULE_DERIVED_NOT_HUMAN_REVIEWED", "split": td3_cases.PERSON_SPLIT[int(c["personSeed"][1:])],
                     "processingStatus": "READY", "limitations": LIMIT_SEM if sem else LIMIT_TD3, "visual": False, "indianSpecimenClaim": False})
    annotations: dict[str, dict] = {}
    if with_images:
        IMAGE_DIR.mkdir(parents=True, exist_ok=True)
        for i, p in enumerate(images.IMG_PERSONS):
            tpl = p[6]
            for variant in images.VARIANTS:
                sid = f"img-p{i:02d}-{variant}"
                t = images.truth(i)
                data = images.image_bytes(t, variant)
                (IMAGE_DIR / f"{sid}.jpg").write_bytes(data)
                annotations[sid] = {"viz": t["viz"], "mrz": t["mrz"], "tamper": None}
                rows.append(_img_row(sid, tpl, i, variant, data, [variant] if variant != "clean" else []))
            sid = f"img-p{i:02d}-clean-viztamper"       # same person, same split: a VIZ/MRZ disagreement by construction
            t = images.truth(i, tamper="number")
            data = images.image_bytes(t, "clean")
            (IMAGE_DIR / f"{sid}.jpg").write_bytes(data)
            annotations[sid] = {"viz": t["viz"], "mrz": t["mrz"], "tamper": "number"}
            rows.append(_img_row(sid, tpl, i, "clean", data, ["viz_number_altered"]))
        for mid, data, desc in images.malformed():
            sid = f"img-malformed-{mid}"
            (IMAGE_DIR / f"{sid}.bin").write_bytes(data)
            annotations[sid] = {"malformed": True, "description": desc}
            rows.append({"sampleId": sid, "datasetId": "DS-PROJECT-GENERATED", "sourceRef": f"datasets/passport_eval/images/{sid}.bin",
                         "evidenceTier": "MOCK_DOCUMENT_ROBUSTNESS", "category": "MOCK", "licenceStatus": "PROJECT_GENERATED", "passportProfile": None,
                         "templateId": "MALFORMED_INPUTS", "personSeed": f"NONE-{mid}", "captureType": "MALFORMED_BYTES", "degradations": ["malformed"],
                         "expected": {"rejected": True, "description": desc}, "reviewStatus": "RULE_DERIVED_NOT_HUMAN_REVIEWED", "split": "train",
                         "processingStatus": "READY", "limitations": "Input that must be rejected cleanly; no document content.", "visual": False,
                         "indianSpecimenClaim": False, "sha256": sha(data)})
        ANNOTATIONS.write_text(json.dumps({"schema": "passport-image-annotations/1", "note": "Fictitious values only. Generator inputs.",
                                           "annotations": annotations}, indent=1), encoding="utf8")
    problems = validate.validate_corpus(rows) + registry.validate(registry.load())
    if not with_images:      # fixtures only: never overwrite a full manifest with an image-less one
        return {"rows": len(rows), "problems": problems, "datasetVersion": None, "note": "fixtures written; manifest NOT rewritten (--no-images)"}
    manifest = {"schema": "passport-eval-manifest/1", "datasetVersion": None, "registry": "registry.json",
                "evidenceTiers": sorted(validate.TIERS), "verifiedIndianLayoutSamples": 0, "samples": rows}
    body = json.dumps(manifest["samples"], sort_keys=True).encode()
    manifest["datasetVersion"] = sha(body)[:16]
    MANIFEST.write_text(json.dumps(manifest, indent=1), encoding="utf8")
    return {"rows": len(rows), "problems": problems, "datasetVersion": manifest["datasetVersion"]}


def _img_row(sid, tpl, i, variant, data, degr) -> dict:
    return {"sampleId": sid, "datasetId": "DS-PROJECT-GENERATED", "sourceRef": f"datasets/passport_eval/images/{sid}.jpg",
            "evidenceTier": "MOCK_DOCUMENT_ROBUSTNESS", "category": "MOCK", "licenceStatus": "PROJECT_GENERATED", "passportProfile": None,
            "templateId": tpl, "personSeed": f"IMG{i:02d}", "captureType": "GENERATED_PAGE_" + variant.upper(), "degradations": degr,
            "expected": {"annotationFile": "image_annotations.json", "key": sid}, "reviewStatus": "RULE_DERIVED_NOT_HUMAN_REVIEWED",
            "split": images.TEMPLATES[tpl], "processingStatus": "READY", "limitations": LIMIT_IMG, "visual": True, "specimenMarking": True,
            "indianSpecimenClaim": False, "imageBytes": len(data), "sha256": sha(data)}


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--no-images", action="store_true")
    r = build(not ap.parse_args().no_images)
    print(json.dumps({k: v for k, v in r.items()}, indent=1))
