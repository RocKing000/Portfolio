"""Per-field evidence record.  The seven concepts of the brief are kept as SEPARATE attributes and are never combined.

* raw_ocr_confidence  engine score as reported (an uncalibrated model output, NOT a probability of correctness)
* format_signal       True/False/None from a field-format rule
* mrz_check           VALID / INVALID / NOT_APPLICABLE / UNREADABLE from ICAO check digits
* viz_mrz             status from comparison.py
* region_quality      measured numbers for the image region (sharpness, glare share, ...); never a percentage of 'correctness'
* calibrated_probability  None until a calibration exists for exactly this (field, layout, engine, config) key
* the final processing decision lives in decision.py and is made by .NET policy; nothing here is a threshold
"""
from __future__ import annotations

from dataclasses import dataclass, field
from typing import Mapping, Optional


@dataclass(frozen=True)
class CalibrationKey:
    field: str
    layout_profile: str
    ocr_engine: str
    ocr_config: str


@dataclass(frozen=True)
class Calibration:
    """Provenance of a calibrated probability.  Only an independently labelled calibration set can justify one."""
    key: CalibrationKey
    calibration_set_id: str
    n_labelled: int
    method: str                    # e.g. "isotonic", "temperature"; recorded, not interpreted here


@dataclass(frozen=True)
class FieldEvidence:
    field: str
    raw_ocr_confidence: Optional[float] = None
    format_signal: Optional[bool] = None
    mrz_check: str = "NOT_APPLICABLE"
    viz_mrz: Optional[str] = None
    region_quality: Mapping[str, float] = field(default_factory=dict)
    calibrated_probability: Optional[float] = None
    calibration: Optional[Calibration] = None

    def __post_init__(self):
        if self.calibrated_probability is not None:
            c = self.calibration
            if c is None or not c.calibration_set_id or c.n_labelled <= 0 or c.key.field != self.field:
                raise ValueError("a calibrated probability needs the provenance of a calibration set for this exact field")
            if not 0.0 <= self.calibrated_probability <= 1.0:
                raise ValueError("probability out of range")
        if self.raw_ocr_confidence is not None and not 0.0 <= self.raw_ocr_confidence <= 1.0:
            raise ValueError("raw OCR confidence out of range")


def with_calibration(ev: FieldEvidence, probability: float, calibration: Calibration, *, layout_profile: str, ocr_engine: str, ocr_config: str) -> FieldEvidence:
    """The only supported way to attach a probability: the calibration key must match this reading's layout, engine and config."""
    k = calibration.key
    if (k.field, k.layout_profile, k.ocr_engine, k.ocr_config) != (ev.field, layout_profile, ocr_engine, ocr_config):
        raise ValueError("calibration was fitted for a different field, layout, engine or configuration")
    return FieldEvidence(ev.field, ev.raw_ocr_confidence, ev.format_signal, ev.mrz_check, ev.viz_mrz, ev.region_quality, probability, calibration)
