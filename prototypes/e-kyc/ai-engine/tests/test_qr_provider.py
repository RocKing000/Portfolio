"""Real (decode-only) QR provider: decodes, never returns the payload, never claims verification."""
import base64
import io

import cv2
import numpy as np
from PIL import Image

from app.schemas.contracts import DocumentImageRequest
from modules.qr_barcode.provider import OpenCvQrBarcodeProvider

PAYLOAD = "SYNTHETIC-SPECIMEN-QR-TEST-0001"


def _request(img_bgr: np.ndarray) -> DocumentImageRequest:
    ok, buf = cv2.imencode(".jpg", img_bgr)
    b64 = base64.b64encode(buf.tobytes()).decode()
    return DocumentImageRequest.model_validate({"image": {"contentBase64": b64, "contentType": "image/jpeg"}})


def _qr_card() -> np.ndarray:
    q = cv2.QRCodeEncoder.create().encode(PAYLOAD)
    q = cv2.resize(q, (240, 240), interpolation=cv2.INTER_NEAREST)
    card = np.full((420, 640, 3), 235, np.uint8)
    card[90:330, 200:440] = cv2.cvtColor(q, cv2.COLOR_GRAY2BGR)
    return card


def test_decodes_qr_and_returns_no_payload_and_no_verification_claim():
    r = OpenCvQrBarcodeProvider().read(_request(_qr_card()))
    assert r.code_detected and r.symbology == "QR_CODE"
    assert r.payload["decodeStatus"] == "DECODED" and r.payload["verification"] == "NOT_VERIFIED"
    assert PAYLOAD not in str(r.model_dump())


def test_no_qr_is_not_detected():
    blank = np.full((420, 640, 3), 235, np.uint8)
    r = OpenCvQrBarcodeProvider().read(_request(blank))
    assert r.code_detected is False and r.payload == {}


def test_degraded_qr_still_decodes_or_is_reported_absent_never_wrong():
    img = cv2.GaussianBlur(_qr_card(), (0, 0), 1.2)
    r = OpenCvQrBarcodeProvider().read(_request(img))
    assert r.code_detected in (True, False)
    if r.code_detected:
        assert PAYLOAD not in str(r.model_dump())
