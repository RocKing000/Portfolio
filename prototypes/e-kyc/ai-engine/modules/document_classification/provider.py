"""Document classification.

Interface: ``DocumentClassificationProvider``. The mock picks a document type
deterministically from the image hash (or honours ``documentTypeHint``).
"""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import (
    DocumentClassificationResponse,
    DocumentImageRequest,
    DocumentType,
    MockScenario,
)
from modules._shared import confidence, resolve_outcome, status_for

_TYPES = [DocumentType.PAN, DocumentType.AADHAAR, DocumentType.PASSPORT, DocumentType.DRIVING_LICENSE]


class DocumentClassificationProvider(Protocol):
    name: str

    def classify(self, request: DocumentImageRequest) -> DocumentClassificationResponse: ...


class MockDocumentClassificationProvider:
    name = "mock"

    def classify(self, request: DocumentImageRequest) -> DocumentClassificationResponse:
        img = decode_image(request.image)
        outcome = resolve_outcome(request.scenario, assess_quality(img))
        rng = img.rng("classify")
        if outcome == MockScenario.FAILURE:
            doc_type = DocumentType.UNKNOWN
        elif request.document_type_hint and request.document_type_hint != DocumentType.UNKNOWN:
            doc_type = request.document_type_hint
        else:
            doc_type = rng.choice(_TYPES)
        return DocumentClassificationResponse(
            status=status_for(outcome),
            document_type=doc_type,
            side=request.side,
            confidence=confidence(rng, outcome),
        )
