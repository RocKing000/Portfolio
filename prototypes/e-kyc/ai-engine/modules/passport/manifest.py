"""Dataset manifest rules (docs/passport/PASSPORT_DATASET_POLICY.md): required fields, categories, and split-leakage detection."""
from __future__ import annotations

from collections import defaultdict
from typing import Iterable, Mapping

REQUIRED_KEYS = ("sampleId", "category", "layoutProfile", "captureType", "degradations", "annotatedFields", "annotationReviewer",
                 "reviewStatus", "split", "sourceLicenceRef", "templateId", "personSeed")
CATEGORIES = {"SYNTHETIC_SPECIMEN", "PUBLIC_MOCK", "CONSENTED_REAL"}
SPLITS = {"train", "calibration", "locked_test"}
REVIEW_OK = "HUMAN_REVIEWED"


def validate_manifest(rows: Iterable[Mapping]) -> list[str]:
    rows = list(rows)
    problems: list[str] = []
    seen = set()
    for r in rows:
        sid = r.get("sampleId", "?")
        for k in REQUIRED_KEYS:
            if k not in r or r[k] in (None, ""):
                if k == "degradations" and r.get(k) == []:
                    continue
                problems.append(f"{sid}: missing {k}")
        if sid in seen:
            problems.append(f"{sid}: duplicate sampleId")
        seen.add(sid)
        if r.get("category") not in CATEGORIES:
            problems.append(f"{sid}: bad category")
        if r.get("split") not in SPLITS:
            problems.append(f"{sid}: bad split")
        if r.get("category") == "SYNTHETIC_SPECIMEN" and not r.get("specimenMarking"):
            problems.append(f"{sid}: synthetic sample without SPECIMEN marking flag")
        if r.get("category") == "CONSENTED_REAL" and not r.get("consentRef"):
            problems.append(f"{sid}: consented sample without consent reference")
        if r.get("split") in ("calibration", "locked_test") and r.get("reviewStatus") != REVIEW_OK:
            problems.append(f"{sid}: {r.get('split')} sample is not human reviewed")
    # leakage: a template, person seed or source must not straddle splits
    for key in ("templateId", "personSeed", "sourceLicenceRef"):
        by: dict[str, set] = defaultdict(set)
        for r in rows:
            if r.get(key):
                by[r[key]].add(r.get("split"))
        for value, splits in by.items():
            if key == "sourceLicenceRef":
                continue  # a licence reference may legitimately cover several splits; template/person may not
            if len(splits) > 1:
                problems.append(f"leakage: {key}={value} appears in {sorted(s for s in splits if s)}")
    return problems
