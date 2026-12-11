"""Loads and validates the canonical OCR field registry (shared/ocr-registry/ocr-field-registry.v1.json).

The registry is the single source of truth for document, field, masking and storage definitions; the .NET API embeds the
same file and the Angular app imports it. `catalogue/indian_documents.v3.yaml` is the superseded predecessor: nothing
reads it at run time, and tests/test_registry.py checks that the registry preserves its definitions.
"""
from __future__ import annotations

import json
import os
import re
from dataclasses import dataclass, field
from functools import lru_cache
from pathlib import Path
from typing import Optional

from modules.document_validation.validators import VALIDATORS

CATALOGUE_PATH = Path(os.environ.get("EKYC_OCR_REGISTRY") or
                      Path(__file__).resolve().parents[2] / "shared" / "ocr-registry" / "ocr-field-registry.v1.json")
SENSITIVITIES = {"PRIMARY_IDENTIFIER", "SECONDARY_IDENTIFIER", "PERSONAL", "DOCUMENT_META"}
UNCERTAINTY_POLICIES = {"HUMAN_REVIEW", "RECAPTURE_THEN_REVIEW"}
SIDES = ("FRONT", "BACK")


@dataclass(frozen=True)
class FieldSpec:
    name: str
    label: str
    type: str
    required: bool
    validator: str
    sensitivity: str
    aliases: tuple[str, ...] = ()
    required_group: Optional[str] = None
    derived: bool = False
    canonical_key: str = ""
    side: Optional[str] = None  # a page-specific field (passport address page); None = any side


@dataclass(frozen=True)
class Keyword:
    text: str
    weight: float


@dataclass(frozen=True)
class Pattern:
    regex: re.Pattern
    weight: float


EXPIRY_RULES = {"VALID_THROUGH_EXPIRY_DATE"}
EXPIRY_ACTIONS = {"REJECT"}


@dataclass(frozen=True)
class ExpiryRule:
    field: str
    rule: str
    on_expired: str


@dataclass(frozen=True)
class DocumentSpec:
    id: str
    display_name: str
    primary_identifier: str
    keywords: tuple[Keyword, ...]
    patterns: tuple[Pattern, ...]
    fields: tuple[FieldSpec, ...]
    expiry: Optional[ExpiryRule] = None
    uncertainty_policy: str = "RECAPTURE_THEN_REVIEW"
    full_text: bool = False

    def field(self, name: str) -> FieldSpec:
        return next(f for f in self.fields if f.name == name)


@dataclass(frozen=True)
class Catalogue:
    version: str
    high: float
    low: float
    min_score: float
    strong_score: float
    documents: dict[str, DocumentSpec] = field(default_factory=dict)
    registry_version: str = ""


class CatalogueError(ValueError):
    pass


def parse_catalogue(raw: dict) -> Catalogue:
    try:
        canonical = raw.get("canonicalFields")
        docs: dict[str, DocumentSpec] = {}
        for doc_id, d in raw["documents"].items():
            fields = tuple(
                FieldSpec(
                    name=f["name"], label=f["label"], type=f["type"], required=bool(f.get("required", False)),
                    validator=f["validator"], sensitivity=f["sensitivity"], aliases=tuple(f.get("aliases", [])),
                    required_group=f.get("requiredGroup"), derived=bool(f.get("derived", False)),
                    canonical_key=f.get("canonicalKey", ""), side=f.get("side"),
                )
                for f in d["fields"]
            )
            if len({f.name for f in fields}) != len(fields):
                raise CatalogueError(f"{doc_id}: duplicate field name")
            for f in fields:
                if f.validator not in VALIDATORS:
                    raise CatalogueError(f"{doc_id}.{f.name}: unknown validator '{f.validator}'")
                if f.sensitivity not in SENSITIVITIES:
                    raise CatalogueError(f"{doc_id}.{f.name}: unknown sensitivity '{f.sensitivity}'")
                if f.side is not None and f.side not in SIDES:
                    raise CatalogueError(f"{doc_id}.{f.name}: unknown side '{f.side}'")
                if canonical is not None and f.canonical_key not in canonical:
                    raise CatalogueError(f"{doc_id}.{f.name}: unknown canonical key '{f.canonical_key}'")
            primaries = [f.name for f in fields if f.sensitivity == "PRIMARY_IDENTIFIER"]
            if primaries != [d["primaryIdentifier"]]:
                raise CatalogueError(f"{doc_id}: exactly one PRIMARY_IDENTIFIER field must match primaryIdentifier")
            expiry = None
            if d.get("expiry") is not None:
                e = d["expiry"]
                expiry = ExpiryRule(field=e["field"], rule=e["rule"], on_expired=e["onExpired"])
                target = next((f for f in fields if f.name == expiry.field), None)
                if target is None or not target.required or target.type != "date":
                    raise CatalogueError(f"{doc_id}: expiry.field must name a required date field")
                if expiry.rule not in EXPIRY_RULES or expiry.on_expired not in EXPIRY_ACTIONS:
                    raise CatalogueError(f"{doc_id}: unknown expiry rule or action")
            policy = d.get("uncertaintyPolicy", "RECAPTURE_THEN_REVIEW")
            if policy not in UNCERTAINTY_POLICIES:
                raise CatalogueError(f"{doc_id}: unknown uncertaintyPolicy '{policy}'")
            cls = d["classification"]
            docs[doc_id] = DocumentSpec(
                id=doc_id, display_name=d["displayName"], primary_identifier=d["primaryIdentifier"],
                keywords=tuple(Keyword(k["text"].upper(), float(k["weight"])) for k in cls.get("keywords", [])),
                patterns=tuple(Pattern(re.compile(p["regex"]), float(p["weight"])) for p in cls.get("patterns", [])),
                fields=fields, expiry=expiry, uncertainty_policy=policy, full_text=bool(d.get("fullText", False)),
            )
        cat = Catalogue(
            version=str(raw.get("catalogueVersion") or raw["version"]), high=float(raw["thresholds"]["high"]),
            low=float(raw["thresholds"]["low"]), min_score=float(raw["classification"]["minScore"]),
            strong_score=float(raw["classification"]["strongScore"]), documents=docs,
            registry_version=str(raw.get("registryVersion", "")),
        )
    except (KeyError, TypeError) as exc:
        raise CatalogueError(f"Catalogue is malformed: missing {exc}") from exc
    if not 0 < cat.low < cat.high <= 1:
        raise CatalogueError("Thresholds must satisfy 0 < low < high <= 1")
    return cat


@lru_cache(maxsize=1)
def load_catalogue(path: Path = CATALOGUE_PATH) -> Catalogue:
    with open(path, encoding="utf-8") as fh:
        return parse_catalogue(json.load(fh))
