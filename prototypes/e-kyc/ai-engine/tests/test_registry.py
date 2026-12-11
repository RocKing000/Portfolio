"""The canonical registry preserves the superseded YAML catalogue; every difference is listed here explicitly."""
import json
from pathlib import Path

import yaml

from modules.catalogue import CATALOGUE_PATH, load_catalogue

REGISTRY = json.loads(CATALOGUE_PATH.read_text(encoding="utf-8"))
LEGACY = yaml.safe_load((Path(__file__).resolve().parents[1] / "catalogue" / "indian_documents.v3.yaml").read_text(encoding="utf-8"))

# Additions approved for the OCR MVP. Anything else that differs fails.
ADDED_FIELDS = {"PASSPORT": {"fatherName", "motherName", "spouseName", "address", "previousPassportNumber", "fileNumber"}}
FIELD_KEYS = ("label", "type", "required", "validator", "sensitivity", "aliases", "requiredGroup", "derived")
MASKED = {"PRIMARY_IDENTIFIER", "SECONDARY_IDENTIFIER"}


def test_thresholds_and_classification_are_unchanged():
    assert REGISTRY["thresholds"] == LEGACY["thresholds"]
    assert REGISTRY["classification"] == LEGACY["classification"]
    for doc, spec in LEGACY["documents"].items():
        assert REGISTRY["documents"][doc]["classification"] == spec["classification"], doc
        assert REGISTRY["documents"][doc].get("expiry") == spec.get("expiry"), doc


def test_every_legacy_document_and_field_is_preserved_and_additions_are_listed():
    assert set(REGISTRY["documents"]) == set(LEGACY["documents"])
    for doc, spec in LEGACY["documents"].items():
        new = REGISTRY["documents"][doc]
        assert new["displayName"] == spec["displayName"] and new["primaryIdentifier"] == spec["primaryIdentifier"]
        by_name = {f["name"]: f for f in new["fields"]}
        assert set(by_name) - {f["name"] for f in spec["fields"]} == ADDED_FIELDS.get(doc, set()), doc
        for old in spec["fields"]:
            for key in FIELD_KEYS:
                assert by_name[old["name"]].get(key) == old.get(key), (doc, old["name"], key)


def test_every_field_has_one_canonical_definition_with_a_consistent_sensitivity_and_masking():
    canonical = REGISTRY["canonicalFields"]
    used = set()
    for doc, spec in REGISTRY["documents"].items():
        for f in spec["fields"]:
            c = canonical[f["canonicalKey"]]
            used.add(f["canonicalKey"])
            # an identifier is never less protected than its canonical definition, and the reverse
            assert (f["sensitivity"] in MASKED) == (c["sensitivity"] in MASKED), (doc, f["name"])
            assert c["maskingPolicy"] in REGISTRY["maskingPolicies"] and c["storagePolicy"] in REGISTRY["storagePolicies"]
    assert used == set(canonical)


def test_policies_required_by_the_owner():
    docs = REGISTRY["documents"]
    for doc in ("AADHAAR", "PAN", "PASSPORT"):
        assert docs[doc]["fullText"] and docs[doc]["uncertaintyPolicy"] == "HUMAN_REVIEW"
    assert [(p["side"], p["role"], p["mandatory"]) for p in docs["PASSPORT"]["pages"]] == [
        ("FRONT", "INFO_PAGE", True), ("BACK", "ADDRESS_PAGE", True)]
    assert load_catalogue().registry_version == REGISTRY["registryVersion"]
