"""Document classification.

Interface: ``DocumentClassificationProvider``.

``OcrDocumentClassificationProvider`` reads the text with the local OCR engine and scores it with the catalogue keywords
(``modules.field_extraction.classify``). ``documentTypeHint`` is never used as the answer. UNKNOWN when unsure.
``confidence`` is a keyword score, not a calibrated probability, and says nothing about authenticity.

The mock picks a type deterministically from the image hash (or honours ``documentTypeHint``); test mode only.
"""
from __future__ import annotations

import base64
import re
from typing import Optional, Protocol

from app.common.imaging import assess_quality, decode_image
from app.core.config import settings
from app.schemas.contracts import (
    DocumentClassificationResponse,
    DocumentImageRequest,
    DocumentSide,
    DocumentType,
    MockScenario,
    ProcessingStatus,
)
from modules._shared import confidence, resolve_outcome, status_for
from modules.field_extraction.classify import classify, is_address_page
from modules.image_preprocessing.preprocess import ImageRejected, PreprocessOptions, preprocess
from modules.ocr.service import get_ocr_service

_TYPES = [DocumentType.PAN, DocumentType.AADHAAR, DocumentType.PASSPORT, DocumentType.DRIVING_LICENSE]


class DocumentClassificationProvider(Protocol):
    name: str

    def classify(self, request: DocumentImageRequest) -> DocumentClassificationResponse: ...


def identify_page(document_type: Optional[str], texts: list[str]) -> tuple[Optional[str], Optional[DocumentSide]]:
    """(page code, side) for the two-sided documents the text rules can tell apart; (None, None) when they cannot."""
    joined = " ".join(texts).upper()
    if document_type in (None, "PASSPORT") and is_address_page(texts):
        return "PASSPORT_ADDRESS", DocumentSide.BACK
    born = re.search(r"DATE OF BIRTH|\bDOB\b", joined)
    if document_type == "PASSPORT" and (born or "P<" in joined.replace(" ", "")):
        return "PASSPORT_INFO", DocumentSide.FRONT
    if document_type == "AADHAAR":
        address = "ADDRESS" in joined
        if born and not address:
            return "AADHAAR_FRONT", DocumentSide.FRONT
        if address and not born:
            return "AADHAAR_BACK", DocumentSide.BACK
    return None, None


class OcrDocumentClassificationProvider:
    name = "ocr"
    uses_ocr = True  # the route runs it under the OCR service's concurrency limit and timeout

    def classify(self, request: DocumentImageRequest) -> DocumentClassificationResponse:
        service = get_ocr_service()
        opts = PreprocessOptions(max_bytes=settings.max_image_bytes)
        try:
            raw = base64.b64decode(request.image.content_base64, validate=True)
        except ValueError as exc:
            raise ImageRejected("INVALID_BASE64", "Image is not valid base64") from exc
        if service.engine.is_mock:  # synthetic text is made from the hint: it can never be the answer
            preprocess(raw, opts)
            return DocumentClassificationResponse(
                status=ProcessingStatus.UNAVAILABLE, is_mock=False, provider=self.name,
                document_type=DocumentType.UNKNOWN, side=request.side, confidence=0.0,
                warnings=["OCR_ENGINE_SIMULATED"])
        try:
            image = preprocess(raw, opts).image
        except ImageRejected as exc:
            if exc.code != "IMAGE_TOO_DARK":
                raise
            return self._answer(request, [], "IMAGE_TOO_DARK")
        texts = [line.text for line in service.engine.recognise(image, side=request.side.value).lines]
        return self._answer(request, texts)

    def _answer(self, request: DocumentImageRequest, texts: list[str], problem: Optional[str] = None):
        catalogue = get_ocr_service().catalogue
        found = classify(texts, catalogue)  # no hint
        sure = found.document_type if found.confidence >= catalogue.low else None
        page, side = identify_page(sure, texts)
        warnings = [problem] if problem else []
        if not texts and not problem:
            warnings.append("NO_DOCUMENT_TEXT")
        if sure is None:
            warnings.append("DOCUMENT_NOT_RECOGNISED")
        warnings.append(f"PAGE_{page}" if page else "PAGE_NOT_IDENTIFIED")
        if side and side != request.side:
            warnings.append("PAGE_DIFFERS_FROM_REQUESTED_SIDE")
        hint = request.document_type_hint
        if sure and hint and hint != DocumentType.UNKNOWN and hint.value != sure:
            warnings.append("DOCUMENT_TYPE_MISMATCH")
        good = sure is not None and found.confidence >= catalogue.high and not (side and side != request.side)
        return DocumentClassificationResponse(
            status=ProcessingStatus.SUCCESS if good else ProcessingStatus.LOW_CONFIDENCE,
            is_mock=False, provider=self.name,
            document_type=DocumentType(sure) if sure else DocumentType.UNKNOWN,
            side=side or request.side,  # the requested side, unchanged, when the page was not identified
            confidence=found.confidence, warnings=warnings)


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
