"""Service configuration. Values can be overridden with EKYC_* environment variables."""
from __future__ import annotations

import os
from pathlib import Path
from dataclasses import dataclass, field


def _env(name: str, default: str) -> str:
    return os.environ.get(f"EKYC_{name}", default)


@dataclass(frozen=True)
class Settings:
    service_name: str = "ekyc-processing-service"
    version: str = "0.1.0"
    host: str = field(default_factory=lambda: _env("AI_HOST", "127.0.0.1"))
    port: int = field(default_factory=lambda: int(_env("AI_PORT", "8000")))
    max_image_bytes: int = field(default_factory=lambda: int(_env("AI_MAX_IMAGE_BYTES", str(6 * 1024 * 1024))))
    # Decision D11: callers prove themselves with this key (EKYC_SERVICE_KEY, header X-EKYC-Service-Key). With no key only
    # health is served, unless EKYC_ALLOW_UNAUTHENTICATED=true is set explicitly. Kept out of repr so it is never logged.
    service_key: str = field(default_factory=lambda: _env("SERVICE_KEY", "").strip(), repr=False)
    allow_unauthenticated: bool = field(default_factory=lambda: _env("ALLOW_UNAUTHENTICATED", "").strip().lower() == "true")
    # Simple (non-ML) image quality gates used by the mock providers.
    min_brightness: float = 35.0
    max_brightness: float = 245.0
    min_contrast: float = 10.0
    # Simulated processing latency so the UI's processing states are visible.
    simulated_latency_ms: int = field(default_factory=lambda: int(_env("AI_SIMULATED_LATENCY_MS", "350")))
    log_level: str = field(default_factory=lambda: _env("AI_LOG_LEVEL", "INFO"))
    # Phase 2 OCR (document analysis). Engine: rapidocr (local PP-OCR ONNX models) or mock (synthetic text).
    ocr_engine: str = field(default_factory=lambda: _env("OCR_ENGINE", "rapidocr"))
    ocr_max_concurrency: int = field(default_factory=lambda: int(_env("OCR_MAX_CONCURRENCY", "2")))
    ocr_timeout_seconds: float = field(default_factory=lambda: float(_env("OCR_TIMEOUT_SECONDS", "30")))
    ocr_queue_timeout_seconds: float = field(default_factory=lambda: float(_env("OCR_QUEUE_TIMEOUT_SECONDS", "10")))
    ocr_threads: int = field(default_factory=lambda: int(_env("OCR_THREADS", "4")))
    ocr_det_limit_side: int = field(default_factory=lambda: int(_env("OCR_DET_LIMIT_SIDE", "960")))
    max_request_bytes: int = field(default_factory=lambda: int(_env("AI_MAX_REQUEST_BYTES", str(20 * 1024 * 1024))))
    # IANA time zone whose calendar date is "today" for document expiry (driving licence, rule R1).
    document_time_zone: str = field(default_factory=lambda: _env("DOCUMENT_TIMEZONE", "Asia/Kolkata"))

    # Phase 3 liveness (face analysis). Frame limits are enforced here AND by the .NET backend.
    liveness_detector_model: str = field(default_factory=lambda: _env("LIVENESS_DETECTOR_MODEL", str(Path(__file__).resolve().parents[2] / "models" / "face_detection_yunet" / "face_detection_yunet_2026may.onnx")))
    liveness_max_frames: int = field(default_factory=lambda: int(_env("LIVENESS_MAX_FRAMES", "8")))
    liveness_max_frame_bytes: int = field(default_factory=lambda: int(_env("LIVENESS_MAX_FRAME_BYTES", str(1024 * 1024))))
    liveness_timeout_seconds: float = field(default_factory=lambda: float(_env("LIVENESS_TIMEOUT_SECONDS", "10")))
    liveness_max_concurrency: int = field(default_factory=lambda: int(_env("LIVENESS_MAX_CONCURRENCY", "2")))
    # PAD model: absent by default. Setting these never enables PAD by itself; the model must also be verified and implemented.
    liveness_pad_model: str = field(default_factory=lambda: _env("LIVENESS_PAD_MODEL", ""))
    liveness_pad_sha256: str = field(default_factory=lambda: _env("LIVENESS_PAD_SHA256", ""))

    # Phase 4 face matching. No embedding model is installed or approved; setting these never enables matching by itself.
    portrait_profiles: str = field(default_factory=lambda: _env("PORTRAIT_PROFILES", ""))
    face_match_model: str = field(default_factory=lambda: _env("FACE_MATCH_MODEL", ""))
    face_match_model_sha256: str = field(default_factory=lambda: _env("FACE_MATCH_MODEL_SHA256", ""))
    face_match_max_image_bytes: int = field(default_factory=lambda: int(_env("FACE_MATCH_MAX_IMAGE_BYTES", str(8 * 1024 * 1024))))
    face_match_timeout_seconds: float = field(default_factory=lambda: float(_env("FACE_MATCH_TIMEOUT_SECONDS", "15")))
    face_match_max_concurrency: int = field(default_factory=lambda: int(_env("FACE_MATCH_MAX_CONCURRENCY", "2")))

    # Document identification (identify/1). Request freshness window and replay-cache size are SECURITY POLICY values that
    # the owner has not set: there is no default, 0 means "not configured", and the endpoint refuses to run until both are
    # set explicitly (modules/identification/security.py). Test code sets its own, clearly synthetic, values.
    identify_freshness_seconds: int = field(default_factory=lambda: int(_env("IDENTIFY_FRESHNESS_SECONDS", "0") or "0"))
    identify_nonce_cache_entries: int = field(default_factory=lambda: int(_env("IDENTIFY_NONCE_CACHE_ENTRIES", "0") or "0"))

    def __post_init__(self) -> None:
        from zoneinfo import ZoneInfo  # fail at start-up, not on the first licence, if the zone is unknown
        try:
            ZoneInfo(self.document_time_zone)
        except Exception as exc:  # noqa: BLE001 - ZoneInfoNotFoundError, ValueError
            raise ValueError(f"EKYC_DOCUMENT_TIMEZONE '{self.document_time_zone}' is not a known IANA time zone") from exc


settings = Settings()
