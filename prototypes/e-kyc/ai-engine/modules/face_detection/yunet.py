"""Real face detection (YuNet via OpenCV). Select with EKYC_PROVIDER_FACE_DETECTION=yunet.

The mock provider stays the default so the pre-Phase-3 applicant journey is unchanged while liveness is disabled;
the liveness assessment endpoint always uses this real detector. Face presence is not liveness.
"""
from __future__ import annotations

from app.common.imaging import assess_quality, decode_image
from app.schemas.contracts import FaceBox, FaceDetectionResponse, ProcessingStatus, SingleImageRequest
from modules.liveness.engine import DETECTOR_ID, get_engine


class YuNetFaceDetectionProvider:
    name = DETECTOR_ID

    def detect(self, request: SingleImageRequest) -> FaceDetectionResponse:
        img = decode_image(request.image)
        engine = get_engine()
        obs = engine.analyse(img.image)
        w, h = img.image.width, img.image.height
        faces: list[FaceBox] = []
        warnings: list[str] = []
        if obs.face_count == 1 and obs.face_area_ratio is not None:
            # Box is reported coarsely (centre and size from ratios); landmarks are never returned.
            side_w = int((obs.face_area_ratio * w * h) ** 0.5)
            cx, cy = int((0.5 + (obs.centre_offset_x or 0)) * w), int((0.5 + (obs.centre_offset_y or 0)) * h)
            faces.append(FaceBox(x=max(0, cx - side_w // 2), y=max(0, cy - side_w // 2), width=side_w, height=side_w))
        elif obs.face_count > 1:
            faces = [FaceBox(x=0, y=0, width=0, height=0) for _ in range(obs.face_count)]
        warnings += obs.issues
        return FaceDetectionResponse(
            status=ProcessingStatus.SUCCESS if obs.face_count == 1 else ProcessingStatus.FAILED,
            is_mock=False, provider=DETECTOR_ID, face_count=obs.face_count, faces=faces,
            confidence=obs.detector_score or 0.0, quality=assess_quality(img), warnings=warnings,
        )
