"""Dataset registry (the licence audit as data) and its consistency rules."""
from __future__ import annotations

import json
from functools import lru_cache
from pathlib import Path

REGISTRY_PATH = Path(__file__).resolve().parent / "registry.json"
APPROVED = {"APPROVED_FOR_IMPORT", "PROJECT_GENERATED_APPROVED"}
NOT_APPROVED = "NOT_APPROVED_FOR_IMPORT"
REQUIRED = ("id", "name", "publisher", "officialUrl", "licenceName", "licenceTextRef", "licenceVerification", "accessConditions", "commercialUse",
            "derivatives", "redistribution", "annotationAndTransformPermitted", "localTrainingPermitted", "legalUncertainty", "importStatus", "importedImages")


@lru_cache(maxsize=1)
def load() -> dict:
    return json.loads(REGISTRY_PATH.read_text(encoding="utf8"))


def by_id() -> dict[str, dict]:
    return {d["id"]: d for d in load()["datasets"]}


def validate(reg: dict) -> list[str]:
    problems: list[str] = []
    for d in reg["datasets"]:
        for k in REQUIRED:
            if k not in d or d[k] in (None, ""):
                problems.append(f"{d.get('id', '?')}: missing {k}")
        if d["importStatus"] == NOT_APPROVED and d["importedImages"] != 0:
            problems.append(f"{d['id']}: images imported from a dataset that is not approved")
        if d["importStatus"] == "APPROVED_FOR_IMPORT":
            if not str(d.get("licenceVerification", "")).strip() or "NOT inspected" in d["licenceVerification"] or "NOT read" in d["licenceVerification"]:
                problems.append(f"{d['id']}: approved without a verified licence text")
            if d.get("legalUncertainty") in (None, ""):
                problems.append(f"{d['id']}: approved without stating remaining legal uncertainty")
        if d["importStatus"] not in APPROVED | {NOT_APPROVED}:
            problems.append(f"{d['id']}: unknown importStatus")
    return problems
