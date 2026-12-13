"""What answers when there is no real implementation (decision D7): UNAVAILABLE, never a simulated result.

The other response members carry no information. The backend sends such a case to a person.
"""
from __future__ import annotations

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import (
    DocumentClassificationResponse,
    DocumentDetectionResponse,
    DocumentImageRequest,
    DocumentType,
    FraudDetectionResponse,
    LivenessResponse,
    MrzResponse,
    OcrResponse,
    ProcessingStatus,
    QrBarcodeResponse,
    SingleImageRequest,
)

NAME = "none"


def _answer(module: str) -> dict:
    return {"status": ProcessingStatus.UNAVAILABLE, "is_mock": False, "provider": NAME,
            "warnings": [f"NO_APPROVED_IMPLEMENTATION_{module.upper()}"]}


class UnavailableDocumentDetection:
    name = NAME

    def detect(self, request: DocumentImageRequest) -> DocumentDetectionResponse:
        quality = assess_quality(decode_image(request.image))  # real image statistics; also rejects bad input
        return DocumentDetectionResponse(**_answer("document_detection"), document_detected=False, quality=quality)


class UnavailableDocumentClassification:
    name = NAME

    def classify(self, request: DocumentImageRequest) -> DocumentClassificationResponse:
        decode_image(request.image)
        return DocumentClassificationResponse(**_answer("document_classification"), document_type=DocumentType.UNKNOWN,
                                              side=request.side, confidence=0.0)


class UnavailableOcr:
    name = NAME

    def extract(self, request: DocumentImageRequest) -> OcrResponse:
        decode_image(request.image)
        return OcrResponse(**_answer("ocr"), document_type=DocumentType.UNKNOWN, side=request.side,
                           extracted_data={}, confidence={})


class UnavailableMrz:
    name = NAME

    def read(self, request: DocumentImageRequest) -> MrzResponse:
        decode_image(request.image)
        return MrzResponse(**_answer("mrz"), mrz_detected=False)


class UnavailableQrBarcode:
    name = NAME

    def read(self, request: DocumentImageRequest) -> QrBarcodeResponse:
        decode_image(request.image)
        return QrBarcodeResponse(**_answer("qr_barcode"), code_detected=False)


class UnavailableFraudDetection:
    name = NAME

    def analyse(self, request: DocumentImageRequest) -> FraudDetectionResponse:
        decode_image(request.image)
        return FraudDetectionResponse(**_answer("fraud_detection"), risk_score=0.0, risk_level="UNKNOWN")


class UnavailableLiveness:
    name = NAME

    def check(self, request: SingleImageRequest) -> LivenessResponse:
        decode_image(request.image)
        return LivenessResponse(**_answer("liveness"), liveness_score=0.0, is_live=False, method=NAME)
