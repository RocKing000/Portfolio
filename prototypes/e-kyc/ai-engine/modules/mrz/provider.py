"""MRZ reading (passports). Interface: ``MrzProvider``; mock returns a synthetic MRZ."""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import DocumentImageRequest, DocumentType, MockScenario, MrzResponse
from modules._shared import digits, letters, resolve_outcome, status_for


class MrzProvider(Protocol):
    name: str

    def read(self, request: DocumentImageRequest) -> MrzResponse: ...


class MockMrzProvider:
    name = "mock"

    def read(self, request: DocumentImageRequest) -> MrzResponse:
        img = decode_image(request.image)
        outcome = resolve_outcome(request.scenario, assess_quality(img))
        if request.document_type_hint != DocumentType.PASSPORT or outcome == MockScenario.FAILURE:
            return MrzResponse(status=status_for(outcome), mrz_detected=False)
        rng = img.rng("mrz")
        number = f"{letters(rng, 1)}{digits(rng, 7)}"
        line1 = "P<INDSAMPLE<<PERSON".ljust(44, "<")
        line2 = f"{number}<0IND9505121M3001012<<<<<<<<<<<<<<0"[:44].ljust(44, "<")
        return MrzResponse(
            status=status_for(outcome),
            mrz_detected=True,
            lines=[line1, line2],
            fields={"surname": "SAMPLE", "givenNames": "PERSON", "documentNumber": number, "nationality": "IND"},
            checksum_valid=outcome != MockScenario.SPOOF,
        )
