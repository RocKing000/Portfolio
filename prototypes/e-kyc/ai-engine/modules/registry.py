"""Provider registry: the single place where implementations are chosen.

To plug in a real implementation later, add it here and select it with
``EKYC_PROVIDER_<MODULE>=<name>`` (e.g. ``EKYC_PROVIDER_OCR=tesseract``).

``mock`` providers answer only when EKYC_SYNTHETIC_TEST_MODE=true (decision D7). Otherwise a module left on ``mock``
answers UNAVAILABLE. The two face modules apply the same rule themselves, by refusing the request.

Document detection and classification have a real local implementation, which is their default outside test mode.
"""
from __future__ import annotations

import os
from dataclasses import dataclass
from functools import lru_cache

from app.schemas.programme_contracts import SYNTHETIC_TEST_MODE_ENVIRONMENT
from modules import unavailable
from modules.document_classification.provider import (DocumentClassificationProvider, MockDocumentClassificationProvider,
                                                      OcrDocumentClassificationProvider)
from modules.document_detection.provider import (DocumentDetectionProvider, MockDocumentDetectionProvider,
                                                 OpenCvDocumentDetectionProvider)
from modules.face_detection.provider import FaceDetectionProvider, MockFaceDetectionProvider
from modules.face_detection.yunet import YuNetFaceDetectionProvider
from modules.face_matching.provider import FaceMatchingProvider, MockFaceMatchingProvider
from modules.fraud_detection.provider import FraudDetectionProvider, MockFraudDetectionProvider
from modules.liveness.provider import LivenessProvider, MockLivenessProvider
from modules.mrz.provider import MockMrzProvider, MrzProvider
from modules.ocr.provider import MockOcrProvider, OcrProvider
from modules.qr_barcode.provider import MockQrBarcodeProvider, OpenCvQrBarcodeProvider, QrBarcodeProvider

_AVAILABLE = {
    "document_detection": {"mock": MockDocumentDetectionProvider, "opencv": OpenCvDocumentDetectionProvider},
    "document_classification": {"mock": MockDocumentClassificationProvider, "ocr": OcrDocumentClassificationProvider},
    "ocr": {"mock": MockOcrProvider},
    "mrz": {"mock": MockMrzProvider},
    "qr_barcode": {"mock": MockQrBarcodeProvider, "opencv": OpenCvQrBarcodeProvider},
    "fraud_detection": {"mock": MockFraudDetectionProvider},
    "face_detection": {"mock": MockFaceDetectionProvider, "yunet": YuNetFaceDetectionProvider},
    "face_matching": {"mock": MockFaceMatchingProvider},
    "liveness": {"mock": MockLivenessProvider},
}


_WITHOUT_MOCK = {
    "document_detection": unavailable.UnavailableDocumentDetection,
    "document_classification": unavailable.UnavailableDocumentClassification,
    "ocr": unavailable.UnavailableOcr,
    "mrz": unavailable.UnavailableMrz,
    "qr_barcode": unavailable.UnavailableQrBarcode,
    "fraud_detection": unavailable.UnavailableFraudDetection,
    "liveness": unavailable.UnavailableLiveness,
}


# Real local implementations used when nothing is selected, outside test mode only.
_REAL_DEFAULT = {"document_detection": "opencv", "document_classification": "ocr"}


def synthetic_test_mode() -> bool:
    return os.environ.get(SYNTHETIC_TEST_MODE_ENVIRONMENT, "").strip().lower() == "true"


def _create(module: str):
    default = "mock" if synthetic_test_mode() else _REAL_DEFAULT.get(module, "mock")
    choice = os.environ.get(f"EKYC_PROVIDER_{module.upper()}", default)
    if choice == "mock" and module in _WITHOUT_MOCK and not synthetic_test_mode():
        return _WITHOUT_MOCK[module]()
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
