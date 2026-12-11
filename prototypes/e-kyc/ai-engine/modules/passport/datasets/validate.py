"""Corpus manifest validator (extends the Phase 4.1 `modules.passport.manifest` rules; different, richer row schema).

Detects: missing provenance, missing expected annotations, unreviewed ground truth, duplicate sample ids, template leakage across splits,
person/document leakage across splits, samples from unapproved dataset licences, and samples wrongly labelled as Indian passport specimens.
"""
from __future__ import annotations

from collections import defaultdict
from typing import Iterable, Mapping

from . import registry

TIERS = {"TD3_CONFORMANCE", "MOCK_DOCUMENT_ROBUSTNESS", "SYNTHETIC_INDIAN_FIELD_SEMANTICS", "VERIFIED_INDIAN_LAYOUT"}
SPLITS = {"train", "calibration", "locked_test"}
CATEGORIES = {"SYNTHETIC", "MOCK", "PUBLIC", "CONSENTED"}
# Ground-truth review states.  RULE_DERIVED means the expected value follows by construction from a stated rule (ICAO) or from the
# generator's own input; it is NOT a human annotation and every report says so.
REVIEWED = {"HUMAN_REVIEWED", "RULE_DERIVED_NOT_HUMAN_REVIEWED"}
INDIAN_PROFILES = {"IND_PASSPORT_EPASSPORT_CURRENT", "IND_PASSPORT_LEGACY_BOOKLET"}
REQUIRED = ("sampleId", "datasetId", "sourceRef", "evidenceTier", "category", "licenceStatus", "captureType", "degradations", "expected",
            "reviewStatus", "split", "processingStatus", "limitations")


def validate_corpus(rows: Iterable[Mapping], reg: dict | None = None) -> list[str]:
    rows = list(rows)
    datasets = {d["id"]: d for d in (reg or registry.load())["datasets"]}
    problems: list[str] = []
    seen: set[str] = set()
    for r in rows:
        sid = r.get("sampleId", "?")
        for k in REQUIRED:
            if k not in r or r[k] is None or (r[k] == "" and k != "degradations"):
                problems.append(f"{sid}: missing {k}")
        if sid in seen:
            problems.append(f"{sid}: duplicate sampleId")
        seen.add(sid)
        if r.get("evidenceTier") not in TIERS:
            problems.append(f"{sid}: bad evidenceTier")
        if r.get("split") not in SPLITS:
            problems.append(f"{sid}: bad split")
        if r.get("category") not in CATEGORIES:
            problems.append(f"{sid}: bad category")
        if r.get("expected") in (None, {}, []):
            problems.append(f"{sid}: missing expected annotations")
        if r.get("reviewStatus") not in REVIEWED:
            problems.append(f"{sid}: unreviewed ground truth")
        ds = datasets.get(r.get("datasetId"))
        if ds is None:
            problems.append(f"{sid}: unknown dataset (no provenance)")
        elif ds["importStatus"] not in registry.APPROVED:
            problems.append(f"{sid}: dataset {ds['id']} is not approved for import")
        if r.get("category") in ("SYNTHETIC", "MOCK") and r.get("indianSpecimenClaim"):
            problems.append(f"{sid}: synthetic/mock sample labelled as an Indian passport specimen")
        if r.get("passportProfile") in INDIAN_PROFILES and r.get("evidenceTier") != "VERIFIED_INDIAN_LAYOUT":
            problems.append(f"{sid}: Indian layout profile on a sample that is not a verified specimen")
        if r.get("evidenceTier") == "VERIFIED_INDIAN_LAYOUT":
            if not r.get("verifiedSpecimenRef") or r.get("category") in ("SYNTHETIC", "MOCK"):
                problems.append(f"{sid}: VERIFIED_INDIAN_LAYOUT needs a verified real specimen reference")
        if r.get("category") == "CONSENTED" and not r.get("consentRef"):
            problems.append(f"{sid}: consented sample without consent reference")
        if r.get("category") == "SYNTHETIC" and r.get("visual") and not r.get("specimenMarking"):
            problems.append(f"{sid}: visual synthetic sample without SPECIMEN marking")
    # leakage across splits: a template or a person/document identity may live in exactly one split
    for key in ("templateId", "personSeed"):
        by: dict[str, set] = defaultdict(set)
        for r in rows:
            if r.get(key):
                by[r[key]].add(r.get("split"))
        for value, splits in by.items():
            if len(splits) > 1:
                problems.append(f"leakage: {key}={value} appears in {sorted(s for s in splits if s)}")
    return problems
