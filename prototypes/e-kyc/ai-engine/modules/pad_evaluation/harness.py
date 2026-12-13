"""Evaluation harness for PAD and injection detectors: a manifest of labelled results in, error rates out.

It runs no detector and holds no data. It only does arithmetic on results that were produced elsewhere, and it accepts
synthetic data only (owner decisions D9, D10): every dataset and every result must say ``"synthetic": true``.
A figure computed here describes that synthetic set and nothing else.

Definitions (after ISO/IEC 30107-3):
* APCER, per attack instrument: attacks classified bona fide / attacks of that instrument that got a response.
* BPCER: bona fide presentations classified as attack / bona fide presentations that got a response.
* Non-response rate (APNRR per instrument, BPNRR): no response / all presentations. Always read it with the error rate.
* 95 % Wilson score intervals. A rate with no observations is null, never zero.

Manifest (JSON, unknown members refused):
{"manifestVersion": "1.0", "evaluationType": "PAD" | "INJECTION",
 "subject": {"provider": "...", "model": "...", "version": "...", "operatingPoint": "..."},
 "datasets": [{"datasetId": "...", "synthetic": true, "provenance": "who made it and how", "usageRights": "..."}],
 "results": [{"sampleId": "...", "datasetId": "...", "synthetic": true, "label": "BONA_FIDE" | "ATTACK",
              "attackInstrument": "... (attacks only)", "decision": "BONA_FIDE" | "ATTACK" | "NO_RESPONSE"}]}
"""
from __future__ import annotations

import math
from pathlib import Path
from typing import Literal, Optional

from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator
from pydantic.alias_generators import to_camel

Z_95 = 1.959963984540054  # two-sided 95 % normal quantile


class _Strict(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, extra="forbid", strict=True, frozen=True, str_strip_whitespace=True)


class _SyntheticOnly(_Strict):
    synthetic: bool  # required: there is no default

    @field_validator("synthetic")
    @classmethod
    def _must_be_synthetic(cls, value: bool) -> bool:
        if value is not True:
            raise ValueError("only synthetic data may be evaluated")
        return value


class Subject(_Strict):
    provider: str = Field(min_length=1)
    model: str = Field(min_length=1)
    version: str = Field(min_length=1)
    operating_point: str = Field(min_length=1)  # how decisions were derived; recording it approves nothing


class Dataset(_SyntheticOnly):
    dataset_id: str = Field(min_length=1)
    provenance: str = Field(min_length=1)
    usage_rights: str = Field(min_length=1)


class LabelledResult(_SyntheticOnly):
    sample_id: str = Field(min_length=1)
    dataset_id: str = Field(min_length=1)
    label: Literal["BONA_FIDE", "ATTACK"]
    attack_instrument: Optional[str] = Field(None, min_length=1)
    decision: Literal["BONA_FIDE", "ATTACK", "NO_RESPONSE"]

    @model_validator(mode="after")
    def _instrument_matches_label(self) -> "LabelledResult":
        if (self.label == "ATTACK") != (self.attack_instrument is not None):
            raise ValueError("attackInstrument is required for ATTACK and not allowed for BONA_FIDE")
        return self


class Manifest(_Strict):
    manifest_version: Literal["1.0"]
    evaluation_type: Literal["PAD", "INJECTION"]
    subject: Subject
    datasets: list[Dataset] = Field(min_length=1)
    results: list[LabelledResult] = Field(min_length=1)

    @model_validator(mode="after")
    def _references(self) -> "Manifest":
        dataset_ids = [d.dataset_id for d in self.datasets]
        if len(set(dataset_ids)) != len(dataset_ids):
            raise ValueError("datasetId values must be unique")
        sample_ids = [r.sample_id for r in self.results]
        if len(set(sample_ids)) != len(sample_ids):
            raise ValueError("sampleId values must be unique")
        if any(r.dataset_id not in dataset_ids for r in self.results):
            raise ValueError("every result must name a declared dataset")
        return self


def load_manifest(path: str | Path) -> Manifest:
    """Raises pydantic.ValidationError (a ValueError) for a manifest that is not acceptable."""
    return Manifest.model_validate_json(Path(path).read_text(encoding="utf-8"))


def wilson_interval(errors: int, total: int) -> tuple[float, float] | None:
    if total <= 0:
        return None
    if not 0 <= errors <= total:
        raise ValueError("errors must be between 0 and total")
    z2 = Z_95 * Z_95
    centre = (errors + z2 / 2) / (total + z2)
    half = Z_95 * math.sqrt(errors * (total - errors) / total + z2 / 4) / (total + z2)
    return max(0.0, centre - half), min(1.0, centre + half)


def _rate(count: int, total: int) -> dict:
    interval = wilson_interval(count, total)
    return {"count": count, "total": total, "rate": count / total if total else None,
            "ci95": list(interval) if interval else None}


def _summary(results: list[LabelledResult], error_decision: str) -> tuple[dict, dict]:
    """(error rate over responses, non-response rate over everything)."""
    missing = sum(r.decision == "NO_RESPONSE" for r in results)
    errors = sum(r.decision == error_decision for r in results)
    return _rate(errors, len(results) - missing), _rate(missing, len(results))


def evaluate(manifest: Manifest) -> dict:
    bona_fide = [r for r in manifest.results if r.label == "BONA_FIDE"]
    bpcer, bpnrr = _summary(bona_fide, "ATTACK")
    instruments = {}
    for name in sorted({r.attack_instrument for r in manifest.results if r.attack_instrument}):
        apcer, apnrr = _summary([r for r in manifest.results if r.attack_instrument == name], "BONA_FIDE")
        instruments[name] = {"apcer": apcer, "apnrr": apnrr}
    measured = [(v["apcer"]["rate"], name) for name, v in instruments.items() if v["apcer"]["rate"] is not None]
    worst = max(measured, default=None)
    return {
        "evaluationType": manifest.evaluation_type,
        "subject": manifest.subject.model_dump(by_alias=True),
        "datasets": [d.model_dump(by_alias=True) for d in manifest.datasets],
        "synthetic": True,
        "statement": "Computed on synthetic data only. Not evidence of performance on real people or attacks, and not an approval.",
        # Instruments are never pooled: a large easy set would hide a small hard one.
        "attackInstruments": instruments,
        "worstApcer": None if worst is None else {"attackInstrument": worst[1], "rate": worst[0]},
        "bpcer": bpcer,
        "bpnrr": bpnrr,
    }
