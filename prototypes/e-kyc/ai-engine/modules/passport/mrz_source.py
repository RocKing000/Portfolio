"""Independent MRZ extraction: locate the two TD3 lines in OCR output and parse them with the Phase 4.1 strict parser.

The VIZ is not an input here, and nothing in this module reads the VIZ.  Characters are never altered: `candidate_lines` removes
whitespace only, and `parse_td3` is strict.  An explicit repair PROPOSAL is computed separately (`repair_proposal`) and is never
used to produce the values reconciliation compares; its existence only forces manual review.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from datetime import date
from typing import Optional, Sequence

from modules.ocr.engines import OcrLine

from . import mrz as mrzmod


@dataclass
class MrzSource:
    located: bool                                  # two MRZ-looking lines were found (characters unaltered)
    result: mrzmod.MrzResult = field(repr=False)   # strict parse; NOT_PRESENT when nothing was located.  Hidden from repr: MrzResult prints values
    confidence: Optional[float] = None             # lower of the two lines' raw OCR scores; NOT a probability; None for text-only input
    repair_proposal: Optional[mrzmod.MrzResult] = field(default=None, repr=False)   # a SEPARATE parse after explicit repairs; None when none are proposed

    @property
    def repair_proposed(self) -> bool:
        return self.repair_proposal is not None

    def public(self) -> dict:
        r = self.result
        return {"located": self.located, "status": r.status, "issues": list(r.issues), "checks": dict(r.checks), "confidence": self.confidence,
                "repairProposed": self.repair_proposed, "repairCount": len(self.repair_proposal.repairs) if self.repair_proposal else 0}


def from_lines(line1: str, line2: str, confidence: Optional[float] = None, today: Optional[date] = None) -> MrzSource:
    strict = mrzmod.parse_td3(line1, line2, today)
    proposal = None
    if strict.status != "NOT_PRESENT":
        rep = mrzmod.parse_with_repairs(line1, line2, today)
        if rep.repairs:
            proposal = rep
    return MrzSource(True, strict, confidence, proposal)


def extract_mrz(lines: Sequence[OcrLine], today: Optional[date] = None) -> MrzSource:
    """Locate and strictly parse the MRZ of one page from its OCR lines."""
    cand = mrzmod.candidate_lines([ln.text for ln in lines])
    if cand is None:
        return MrzSource(False, mrzmod.parse_td3("", "", today), None, None)
    cleaned = {re.sub(r"\s+", "", ln.text.upper()): ln.score for ln in lines}
    scores = [cleaned[c] for c in cand if c in cleaned]
    return from_lines(cand[0], cand[1], round(float(min(scores)), 4) if scores else None, today)
