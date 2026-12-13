"""Document classification from OCR text using the catalogue's weighted keywords and identifier patterns."""
from __future__ import annotations

import re
from dataclasses import dataclass
from typing import Optional

from modules.catalogue import Catalogue


@dataclass(frozen=True)
class Classification:
    document_type: Optional[str]  # None = unsupported / not recognised
    confidence: float
    scores: dict[str, float]


def normalise_for_classification(texts: list[str]) -> str:
    t = " ".join(texts).upper()
    t = re.sub(r"[^A-Z0-9<* ]", " ", t.replace("’", "'").replace("'", ""))
    return re.sub(r"\s+", " ", t)


def classify(texts: list[str], catalogue: Catalogue, hint: Optional[str] = None) -> Classification:
    blob = normalise_for_classification(texts)
    raw_upper = " ".join(texts).upper()
    scores: dict[str, float] = {}
    for doc_id, spec in catalogue.documents.items():
        score = 0.0
        for kw in spec.keywords:
            needle = re.sub(r"[^A-Z0-9<* ]", " ", kw.text.replace("'", ""))
            needle = re.sub(r"\s+", " ", needle).strip()
            if needle and re.search(rf"(?<![A-Z0-9]){re.escape(needle)}(?![A-Z0-9])", blob):
                score += kw.weight
            elif "<" in kw.text and kw.text in raw_upper.replace(" ", ""):
                score += kw.weight
        for p in spec.patterns:
            if p.regex.search(raw_upper):
                score += p.weight
        scores[doc_id] = round(score, 2)
    best = max(scores, key=lambda k: (scores[k], k == hint))
    top = scores[best]
    if top < catalogue.min_score:
        return Classification(None, round(min(1.0, top / catalogue.strong_score), 3), scores)
    runner_up = max((v for k, v in scores.items() if k != best), default=0.0)
    margin_penalty = 0.5 if runner_up >= top - 1.0 else 1.0  # ambiguous between two types
    return Classification(best, round(min(1.0, top / catalogue.strong_score) * margin_penalty, 3), scores)


# Printed on an Indian passport's address page and not, by themselves, on other proofs of address.
_ADDRESS_PAGE_MARKS = re.compile(r"NAME OF (FATHER|MOTHER|SPOUSE)|LEGAL GUARDIAN|OLD PASSPORT|FILE NO")
_OTHER_DOCUMENT_MARKS = re.compile(r"UNIQUE IDENTIFICATION|AADHAAR|ELECTION|ELECTORAL|DRIVING LICEN[CS]E|INCOME TAX|ELECTRICITY|\bBILL\b")


def is_address_page(texts: list[str]) -> bool:
    """Is this recognisably a passport address page? Says nothing about whose passport it belongs to, or whether it is genuine."""
    joined = " ".join(texts).upper()
    return "ADDRESS" in joined and bool(_ADDRESS_PAGE_MARKS.search(joined)) and not _OTHER_DOCUMENT_MARKS.search(joined)
