"""Provider registry: the single place where implementations are chosen.

To plug in a real implementation later, add it here and select it with
``EKYC_PROVIDER_<MODULE>=<name>`` (e.g. ``EKYC_PROVIDER_OCR=tesseract``).
Phase 1 only registers ``mock`` providers.
"""
from __future__ import annotations

import os
from dataclasses import dataclass
from functools import lru_cache

from modules.document_classification.provider import DocumentClassificationProvider, MockDocumentClassificationProvider
from modules.document_detection.provider import DocumentDetectionProvider, MockDocumentDetectionProvider
from modules.face_detection.provider import FaceDetectionProvider, MockFaceDetectionProvider
from modules.face_detection.yunet import YuNetFaceDetectionProvider
from modules.face_matching.provider import FaceMatchingProvider, MockFaceMatchingProvider
from modules.fraud_detection.provider import FraudDetectionProvider, MockFraudDetectionProvider
from modules.liveness.provider import LivenessProvider, MockLivenessProvider
from modules.mrz.provider import MockMrzProvider, MrzProvider
from modules.ocr.provider import MockOcrProvider, OcrProvider
from modules.qr_barcode.provider import MockQrBarcodeProvider, OpenCvQrBarcodeProvider, QrBarcodeProvider

_AVAILABLE = {
    "document_detection": {"mock": MockDocumentDetectionProvider},
    "document_classification": {"mock": MockDocumentClassificationProvider},
    "ocr": {"mock": MockOcrProvider},
    "mrz": {"mock": MockMrzProvider},
    "qr_barcode": {"mock": MockQrBarcodeProvider, "opencv": OpenCvQrBarcodeProvider},
    "fraud_detection": {"mock": MockFraudDetectionProvider},
    "face_detection": {"mock": MockFaceDetectionProvider, "yunet": YuNetFaceDetectionProvider},
    "face_matching": {"mock": MockFaceMatchingProvider},
    "liveness": {"mock": MockLivenessProvider},
}


def _create(module: str):
    choice = os.environ.get(f"EKYC_PROVIDER_{module.upper()}", "mock")
    try:
        return _AVAILABLE[module][choice]()
    except KeyError as exc:
        raise RuntimeError(f"Unknown provider '{choice}' for module '{module}'") from exc


@dataclass(frozen=True)
class Providers:
    document_detection: DocumentDetectionProvider
    document_classification: DocumentClassificationProvider
    ocr: OcrProvider
    mrz: MrzProvider
    qr_barcode: QrBarcodeProvider
    fraud_detection: FraudDetectionProvider
    face_detection: FaceDetectionProvider
    face_matching: FaceMatchingProvider
    liveness: LivenessProvider

    def describe(self) -> dict[str, str]:
        return {name: getattr(self, name).name for name in _AVAILABLE}


@lru_cache(maxsize=1)
def get_providers() -> Providers:
    return Providers(**{name: _create(name) for name in _AVAILABLE})
