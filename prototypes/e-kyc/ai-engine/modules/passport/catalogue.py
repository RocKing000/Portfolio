"""Versioned passport layout/field catalogue (catalogue/passport_layouts.v1.json) and the evidence-gated layout resolver."""
from __future__ import annotations

import json
from functools import lru_cache
from pathlib import Path
from typing import Any, Optional

CATALOGUE_PATH = Path(__file__).resolve().parents[2] / "catalogue" / "passport_layouts.v1.json"
UNRESOLVED = "UNSUPPORTED_OR_UNRESOLVED_LAYOUT"
_REQUIREMENTS = {"required", "optional", "generation_dependent", "derived"}
_ACCEPTED_GEOMETRY = {"UNKNOWN", "DOCUMENTED_QUALITATIVE", "VERIFIED_SPECIMEN"}


@lru_cache(maxsize=1)
def load() -> dict[str, Any]:
    return json.loads(CATALOGUE_PATH.read_text(encoding="utf8"))


def validate(cat: dict[str, Any]) -> list[str]:
    """Return a list of problems (empty = consistent).  Enforces the 'do not invent geometry' rule mechanically."""
    problems: list[str] = []
    src = {s["id"]: s for s in cat.get("sources", [])}
    for key in ("schemaVersion", "catalogueVersion", "profiles", "fields", "outcomes", "unresolvedEvidenceGaps"):
        if key not in cat:
            problems.append(f"missing key {key}")
    names = [f["name"] for f in cat.get("fields", [])]
    if len(names) != len(set(names)):
        problems.append("duplicate field name")
    for f in cat.get("fields", []):
        if f.get("requirement") not in _REQUIREMENTS:
            problems.append(f"field {f['name']}: bad requirement")
        if f.get("persistRawText") is not False:
            problems.append(f"field {f['name']}: raw text must not be persisted")
        for e in f.get("evidence", []):
            if e not in src:
                problems.append(f"field {f['name']}: unknown source {e}")
    ids = [p["id"] for p in cat.get("profiles", [])]
    if UNRESOLVED not in ids:
        problems.append("fallback profile missing")
    for p in cat.get("profiles", []):
        for e in p.get("evidence", []):
            if e not in src:
                problems.append(f"profile {p['id']}: unknown source {e}")
        for region, g in p.get("dataPage", {}).items():
            st = g.get("status")
            if st not in _ACCEPTED_GEOMETRY:
                problems.append(f"profile {p['id']}.{region}: bad geometry status {st}")
            if st != "UNKNOWN" and not g.get("evidence"):
                problems.append(f"profile {p['id']}.{region}: geometry without evidence")
            if st == "VERIFIED_SPECIMEN":
                if not any(src.get(e, {}).get("verification") == "VERIFIED_LOCAL_TEXT" and src.get(e, {}).get("provides", "").startswith("specimen") for e in g.get("evidence", [])):
                    problems.append(f"profile {p['id']}.{region}: VERIFIED_SPECIMEN needs a retrieved specimen source")
            if any(k in g for k in ("x", "y", "w", "h", "bbox", "box")) and st != "VERIFIED_SPECIMEN":
                problems.append(f"profile {p['id']}.{region}: coordinates without a verified specimen")
    return problems


def resolve_layout(observations: Optional[dict[str, Any]] = None) -> str:
    """Return a profile id only if the catalogue holds an evidence-backed discriminator for it.  With the evidence gathered so far
    NO profile has one (distinguishingFromLegacy.status == NO_EVIDENCE_BACKED_DISCRIMINATOR), so this always returns the fallback.
    That is intentional: guessing a generation would be inventing a layout."""
    cat = load()
    for p in cat["profiles"]:
        d = p.get("distinguishingFromLegacy", {})
        if d.get("status") == "EVIDENCE_BACKED" and observations and observations.get("profile") == p["id"]:
            return p["id"]
    return UNRESOLVED
