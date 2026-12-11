"""OCR.

Interface: ``OcrProvider``. The mock returns synthetic, clearly fake field values
in the shape a real OCR engine would produce. Identity numbers are masked or
synthetic and never derived from the image content.
"""
from __future__ import annotations

import random
from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import DocumentImageRequest, DocumentSide, DocumentType, MockScenario, OcrResponse
from modules._shared import (
    SYNTHETIC_ADDRESSES,
    SYNTHETIC_FATHERS,
    SYNTHETIC_NAMES,
    confidence,
    digits,
    letters,
    resolve_outcome,
    status_for,
    synthetic_dob,
)


class OcrProvider(Protocol):
    name: str

    def extract(self, request: DocumentImageRequest) -> OcrResponse: ...


def _front_fields(doc_type: DocumentType, rng: random.Random, identity_rng: random.Random) -> dict[str, str]:
    name = identity_rng.choice(SYNTHETIC_NAMES)
    dob = synthetic_dob(identity_rng)
    if doc_type == DocumentType.PAN:
        return {
            "name": name,
            "fatherName": identity_rng.choice(SYNTHETIC_FATHERS),
            "documentNumber": f"{letters(rng, 5)}{digits(rng, 4)}{letters(rng, 1)}",
            "dateOfBirth": dob,
        }
    if doc_type == DocumentType.AADHAAR:
        return {
            "name": name,
            "documentNumber": f"XXXX XXXX {digits(rng, 4)}",
            "dateOfBirth": dob,
            "gender": identity_rng.choice(["M", "F"]),
        }
    if doc_type == DocumentType.PASSPORT:
        return {
            "name": name,
            "documentNumber": f"{letters(rng, 1)}{digits(rng, 7)}",
            "dateOfBirth": dob,
            "nationality": "IND",
            "dateOfExpiry": f"20{rng.randint(28, 35)}-0{rng.randint(1, 9)}-1{rng.randint(0, 9)}",
        }
    if doc_type == DocumentType.DRIVING_LICENSE:
        return {
            "name": name,
            "documentNumber": f"DL{digits(rng, 2)} {digits(rng, 11)}",
            "dateOfBirth": dob,
            "validUntil": f"20{rng.randint(28, 40)}-12-31",
        }
    return {}


def _back_fields(doc_type: DocumentType, rng: random.Random) -> dict[str, str]:
    if doc_type in (DocumentType.AADHAAR, DocumentType.DRIVING_LICENSE):
        return {"address": rng.choice(SYNTHETIC_ADDRESSES)}
    if doc_type == DocumentType.PASSPORT:
        return {"placeOfIssue": "DEMOCITY", "fileNumber": f"DM{digits(rng, 10)}"}
    return {"remarks": "NO ADDITIONAL FIELDS"}


class MockOcrProvider:
    name = "mock"

    def extract(self, request: DocumentImageRequest) -> OcrResponse:
        img = decode_image(request.image)
        outcome = resolve_outcome(request.scenario, assess_quality(img))
        rng = img.rng("ocr")
        doc_type = request.document_type_hint or DocumentType.PAN
        if outcome == MockScenario.FAILURE:
            return OcrResponse(
                status=status_for(outcome),
                document_type=doc_type,
                side=request.side,
                extracted_data={},
                confidence={},
                warnings=["TEXT_NOT_READABLE"],
            )
        # Identity values come from a fixed seed so front/back of one session agree.
        identity_rng = random.Random(doc_type.value)
        data = (
            _front_fields(doc_type, rng, identity_rng)
            if request.side == DocumentSide.FRONT
            else _back_fields(doc_type, rng)
        )
        conf = {k: confidence(rng, outcome) for k in data}
        return OcrResponse(
            status=status_for(outcome),
            document_type=doc_type,
            side=request.side,
            extracted_data=data,
            confidence=conf,
            warnings=["LOW_FIELD_CONFIDENCE"] if outcome == MockScenario.LOW_CONFIDENCE else [],
        )
