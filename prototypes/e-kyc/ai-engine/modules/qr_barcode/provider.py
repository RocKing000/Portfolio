"""QR / barcode reading. Interface: ``QrBarcodeProvider``.

Decoding a code is not verifying it: no provider here checks a signature. The mock returns a synthetic payload and runs only
under EKYC_SYNTHETIC_TEST_MODE=true (its answer is then SIMULATED); otherwise it answers UNAVAILABLE.
"""
from __future__ import annotations

from typing import Protocol

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import (DocumentImageRequest, DocumentSide, DocumentType, MockScenario, ProcessingStatus,
                                   QrBarcodeResponse)
from modules._shared import digits, resolve_outcome, status_for
from modules.liveness.pad import synthetic_test_mode


class QrBarcodeProvider(Protocol):
    name: str

    def read(self, request: DocumentImageRequest) -> QrBarcodeResponse: ...


class MockQrBarcodeProvider:
    name = "mock"

    def read(self, request: DocumentImageRequest) -> QrBarcodeResponse:
        img = decode_image(request.image)
        if not synthetic_test_mode():
            return QrBarcodeResponse(status=ProcessingStatus.UNAVAILABLE, is_mock=False, provider="none", code_detected=False)
        outcome = resolve_outcome(request.scenario, assess_quality(img))
        has_code = (
            request.document_type_hint in (DocumentType.AADHAAR, DocumentType.DRIVING_LICENSE)
            and request.side == DocumentSide.BACK
            and outcome != MockScenario.FAILURE
        )
        if not has_code:
            return QrBarcodeResponse(status=status_for(outcome), code_detected=False)
        rng = img.rng("qr")
        return QrBarcodeResponse(
            status=status_for(outcome),
            code_detected=True,
            symbology="QR_CODE",
            payload={"referenceId": f"MOCK-{digits(rng, 8)}", "verification": "NOT_VERIFIED"},
        )


class OpenCvQrBarcodeProvider:
    """Real QR *decoding* with OpenCV's detector (offline, no model files). Select with EKYC_PROVIDER_QR_BARCODE=opencv.

    Decode-only: a decoded QR code is NOT verified. No signature check is made (Aadhaar secure QR, PAN QR and EPIC QR
    formats are not specified in the sources available to this project), and the payload is never returned: the
    response says only that something decoded, its length and its kind. It does not assume any particular QR format.
    A decoded code is answered with status UNAVAILABLE, because the check a caller needs (verification) cannot be made; this
    keeps a decode from being recorded as a passed check.
    """

    name = "opencv"

    def read(self, request: DocumentImageRequest) -> QrBarcodeResponse:
        import cv2
        import numpy as np

        img = decode_image(request.image)
        bgr = cv2.imdecode(np.frombuffer(img.raw, np.uint8), cv2.IMREAD_COLOR)
        text = _decode_qr(bgr)
        if text is None:
            return QrBarcodeResponse(status=ProcessingStatus.SUCCESS, is_mock=False, provider=self.name, code_detected=False)
        return QrBarcodeResponse(
            status=ProcessingStatus.UNAVAILABLE, is_mock=False, provider=self.name, code_detected=True, symbology="QR_CODE",
            warnings=["QR_DECODED_NOT_VERIFIED"],
            payload={"decodeStatus": "DECODED", "verification": "NOT_VERIFIED", "payloadLength": str(len(text)),
                     "payloadKind": "TEXT"})


def _decode_qr(bgr) -> str | None:
    """Try the image as is, then larger / sharpened / binarised copies. Returns the decoded text or None."""
    import cv2

    det = cv2.QRCodeDetector()
    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    tries = [bgr]
    for f in (1.5, 2.0):
        tries.append(cv2.resize(gray, None, fx=f, fy=f, interpolation=cv2.INTER_CUBIC))
    tries.append(cv2.adaptiveThreshold(gray, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY, 41, 10))
    for im in tries:
        try:
            text, _pts, _ = det.detectAndDecode(im)
        except cv2.error:
            continue
        if text:
            return text
    return None
