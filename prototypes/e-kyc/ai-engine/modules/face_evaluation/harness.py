"""Evaluation harness for 1:1 face matching: a manifest of labelled comparison results in, error rates out, per document type.

It runs no matcher and holds no images, templates or data. It only does arithmetic on results produced elsewhere, and it accepts
synthetic data only (owner decisions D9, D10): every dataset and every result must say ``"synthetic": true``.
It sweeps thresholds; it recommends none. A figure computed here describes that synthetic set and nothing else.

Definitions (after ISO/IEC 19795-1). A match is ``score >= threshold`` (higher scores mean more alike).
* FMR: non-mated comparisons that match / non-mated comparisons that produced a score.
* FNMR: mated comparisons that do not match / mated comparisons that produced a score.
* Failure to enrol: document portraits (distinct referenceId) giving no reference / all document portraits.
* Failure to acquire: selfies (distinct probeId) giving no usable sample / all selfies that reached acquisition.
  A selfie seen only against a portrait that failed to enrol was never acquired and is not counted.
Failures are excluded from FMR and FNMR, so always read the four together. 95 % Wilson score intervals; a rate with no
observations is null, never zero. Document types are never pooled.

Manifest (JSON, unknown members refused):
{"manifestVersion": "1.0", "evaluationType": "FACE_MATCH",
 "subject": {"provider": "...", "model": "...", "version": "...", "scoreDefinition": "..."},
 "datasets": [{"datasetId": "...", "synthetic": true, "provenance": "who made it and how", "usageRights": "..."}],
 "results": [{"comparisonId": "...", "datasetId": "...", "synthetic": true,
              "documentType": "PASSPORT" | "AADHAAR" | "PAN" | "DRIVING_LICENSE" | "VOTER_ID",
              "referenceId": "... (document portrait)", "probeId": "... (selfie)", "pairType": "MATED" | "NON_MATED",
              "outcome": "COMPARED" | "FAILURE_TO_ENROL" | "FAILURE_TO_ACQUIRE", "score": 0.0 (COMPARED only)}]}
"""
from __future__ import annotations

import math
from pathlib import Path
from typing import Literal, Optional, Sequence

from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator
from pydantic.alias_generators import to_camel

from modules.pad_evaluation.harness import Dataset, wilson_interval


class _Strict(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, extra="forbid", strict=True, frozen=True, str_strip_whitespace=True,
                              allow_inf_nan=False)


class Subject(_Strict):
    provider: str = Field(min_length=1)
    model: str = Field(min_length=1)
    version: str = Field(min_length=1)
    score_definition: str = Field(min_length=1)  # what the number is and its range


class ComparisonResult(_Strict):
    comparison_id: str = Field(min_length=1)
    dataset_id: str = Field(min_length=1)
    synthetic: bool  # required: there is no default
    document_type: Literal["PASSPORT", "AADHAAR", "PAN", "DRIVING_LICENSE", "VOTER_ID"]
    reference_id: str = Field(min_length=1)
    probe_id: str = Field(min_length=1)
    pair_type: Literal["MATED", "NON_MATED"]
    outcome: Literal["COMPARED", "FAILURE_TO_ENROL", "FAILURE_TO_ACQUIRE"]
    score: Optional[float] = None

    @field_validator("synthetic")
    @classmethod
    def _must_be_synthetic(cls, value: bool) -> bool:
        if value is not True:
            raise ValueError("only synthetic data may be evaluated")
        return value

    @model_validator(mode="after")
    def _score_matches_outcome(self) -> "ComparisonResult":
        if (self.outcome == "COMPARED") != (self.score is not None):
            raise ValueError("score is required for COMPARED and not allowed otherwise")
        return self


class Manifest(_Strict):
    manifest_version: Literal["1.0"]
    evaluation_type: Literal["FACE_MATCH"]
    subject: Subject
    datasets: list[Dataset] = Field(min_length=1)
    results: list[ComparisonResult] = Field(min_length=1)

    @model_validator(mode="after")
    def _consistent(self) -> "Manifest":
        dataset_ids = [d.dataset_id for d in self.datasets]
        if len(set(dataset_ids)) != len(dataset_ids):
            raise ValueError("datasetId values must be unique")
        if any(r.dataset_id not in dataset_ids for r in self.results):
            raise ValueError("every result must name a declared dataset")
        if len({r.comparison_id for r in self.results}) != len(self.results):
            raise ValueError("comparisonId values must be unique")
        if len({(r.reference_id, r.probe_id) for r in self.results}) != len(self.results):
            raise ValueError("a referenceId and probeId pair may appear only once")
        types: dict[str, str] = {}
        if any(types.setdefault(r.reference_id, r.document_type) != r.document_type for r in self.results):
            raise ValueError("a referenceId belongs to one document type")
        # Enrolment and acquisition are properties of the sample, so every entry naming it must agree.
        no_reference = {r.reference_id for r in self.results if r.outcome == "FAILURE_TO_ENROL"}
        if any(r.reference_id in no_reference and r.outcome != "FAILURE_TO_ENROL" for r in self.results):
            raise ValueError("a referenceId that failed to enrol cannot be compared or reach acquisition")
        no_probe = {r.probe_id for r in self.results if r.outcome == "FAILURE_TO_ACQUIRE"}
        if any(r.probe_id in no_probe and r.outcome == "COMPARED" for r in self.results):
            raise ValueError("a probeId that failed to be acquired cannot be compared")
        return self


def load_manifest(path: str | Path) -> Manifest:
    """Raises pydantic.ValidationError (a ValueError) for a manifest that is not acceptable."""
    return Manifest.model_validate_json(Path(path).read_text(encoding="utf-8"))


def _rate(count: int, total: int) -> dict:
    interval = wilson_interval(count, total)
    return {"count": count, "total": total, "rate": count / total if total else None,
            "ci95": list(interval) if interval else None}


def _by_document(results: list[ComparisonResult], thresholds: Optional[Sequence[float]]) -> dict:
    references = {r.reference_id for r in results}
    not_enrolled = {r.reference_id for r in results if r.outcome == "FAILURE_TO_ENROL"}
    probes = {r.probe_id for r in results if r.outcome != "FAILURE_TO_ENROL"}
    not_acquired = {r.probe_id for r in results if r.outcome == "FAILURE_TO_ACQUIRE"}
    mated = [r.score for r in results if r.outcome == "COMPARED" and r.pair_type == "MATED"]
    non_mated = [r.score for r in results if r.outcome == "COMPARED" and r.pair_type == "NON_MATED"]
    points = sorted(set(thresholds if thresholds is not None else mated + non_mated))
    return {
        "matedComparisons": len(mated),
        "nonMatedComparisons": len(non_mated),
        "failureToEnrol": _rate(len(not_enrolled), len(references)),
        "failureToAcquire": _rate(len(not_acquired), len(probes)),
        "sweep": [{"threshold": t,
                   "fmr": _rate(sum(s >= t for s in non_mated), len(non_mated)),
                   "fnmr": _rate(sum(s < t for s in mated), len(mated))} for t in points],
    }


def evaluate(manifest: Manifest, thresholds: Optional[Sequence[float]] = None) -> dict:
    """``thresholds`` are the points to sweep; by default every score observed for that document type."""
    if thresholds is not None and (not thresholds or not all(math.isfinite(t) for t in thresholds)):
        raise ValueError("thresholds must be a non-empty list of finite numbers")
    types = sorted({r.document_type for r in manifest.results})
    return {
        "evaluationType": manifest.evaluation_type,
        "subject": manifest.subject.model_dump(by_alias=True),
        "datasets": [d.model_dump(by_alias=True) for d in manifest.datasets],
        "synthetic": True,
        "statement": "Computed on synthetic data only. Not evidence of performance on real people, not a threshold "
                     "recommendation and not an approval.",
        "documentTypes": {t: _by_document([r for r in manifest.results if r.document_type == t], thresholds) for t in types},
    }
