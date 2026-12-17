"""API contracts (request/response DTOs) for the E-KYC processing service.

All JSON is camelCase on the wire. Every response carries ``isMock`` so that
consumers can never confuse simulated output with real verification output.
"""
from __future__ import annotations

from enum import Enum
from typing import Literal, Optional

from pydantic import BaseModel, ConfigDict, Field, model_validator
from pydantic.alias_generators import to_camel

from app.schemas.programme_contracts import (AssuranceLayer, CheckOutcome, InjectionAssessment, PadAssessment,
                                        ReasonCategory)


class ApiModel(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True)


# enums
class ProcessingStatus(str, Enum):
    SUCCESS = "SUCCESS"
    LOW_CONFIDENCE = "LOW_CONFIDENCE"
    FAILED = "FAILED"
    SIMULATED = "SIMULATED"  # produced by a mock: never a success, whatever outcome the other fields describe
    # No answer (decision D7): the other fields mean nothing. The backend sends the case to a person.
    UNAVAILABLE = "UNAVAILABLE"  # supported, but nothing approved can run it now
    UNSUPPORTED = "UNSUPPORTED"  # no route exists for this case


class DocumentType(str, Enum):
    PAN = "PAN"
    AADHAAR = "AADHAAR"
    PASSPORT = "PASSPORT"
    DRIVING_LICENSE = "DRIVING_LICENSE"
    VOTER_ID = "VOTER_ID"
    UNKNOWN = "UNKNOWN"


class DocumentSide(str, Enum):
    FRONT = "FRONT"
    BACK = "BACK"


class MockScenario(str, Enum):
    """Lets callers force a deterministic outcome (testing / demos).

    ``AUTO`` derives the outcome from simple image statistics (brightness and
    contrast) so that, for example, covering the camera produces a failure.
    """

    AUTO = "AUTO"
    SUCCESS = "SUCCESS"
    LOW_CONFIDENCE = "LOW_CONFIDENCE"
    FAILURE = "FAILURE"
    SPOOF = "SPOOF"


# shared
class ImagePayload(ApiModel):
    content_base64: str = Field(..., min_length=16, description="Base64 encoded JPEG or PNG")
    content_type: str = Field("image/jpeg", pattern=r"^image/(jpeg|png)$")


class ImageQuality(ApiModel):
    width: int
    height: int
    brightness: float = Field(..., description="Mean luminance 0-255")
    contrast: float = Field(..., description="Luminance standard deviation")
    is_acceptable: bool
    issues: list[str] = []


class BaseResponse(ApiModel):
    status: ProcessingStatus
    is_mock: bool = True
    provider: str = "mock"
    processing_time_ms: int = 0
    warnings: list[str] = []

    @model_validator(mode="after")
    def _mock_is_simulated(self):
        if self.is_mock and self.status not in (ProcessingStatus.UNAVAILABLE, ProcessingStatus.UNSUPPORTED):
            self.status = ProcessingStatus.SIMULATED
        return self


class SingleImageRequest(ApiModel):
    request_id: Optional[str] = Field(None, max_length=64)
    image: ImagePayload
    scenario: MockScenario = MockScenario.AUTO


class CaptureCheckRequest(ApiModel):
    request_id: Optional[str] = Field(None, max_length=64)
    image: ImagePayload
    kind: str = Field("DOCUMENT", pattern=r"^(DOCUMENT|SELFIE)$")
    document_type: Optional[str] = Field(None, max_length=32, pattern=r"^[A-Z_]+$")
    primary_side: bool = True


class CaptureCheckResponse(ApiModel):
    """Issue codes only: no text, values or image data."""
    ready: bool
    issues: list[str] = []
    detected_type: Optional[str] = None


class DocumentImageRequest(SingleImageRequest):
    document_type_hint: Optional[DocumentType] = None
    side: DocumentSide = DocumentSide.FRONT


# document
class DocumentDetectionResponse(BaseResponse):
    document_detected: bool
    corners: list[list[int]] = []
    quality: ImageQuality


class DocumentClassificationResponse(BaseResponse):
    document_type: DocumentType
    side: DocumentSide
    confidence: float


class OcrResponse(BaseResponse):
    document_type: DocumentType
    side: DocumentSide
    extracted_data: dict[str, str]
    confidence: dict[str, float]


class MrzResponse(BaseResponse):
    mrz_detected: bool
    lines: list[str] = []
    fields: dict[str, str] = {}
    checksum_valid: Optional[bool] = None


class QrBarcodeResponse(BaseResponse):
    code_detected: bool
    symbology: Optional[str] = None
    payload: dict[str, str] = {}


class FraudSignal(ApiModel):
    code: str
    severity: str
    description: str


class FraudDetectionResponse(BaseResponse):
    risk_score: float
    risk_level: str
    signals: list[FraudSignal] = []


# face
class FaceBox(ApiModel):
    x: int
    y: int
    width: int
    height: int


class FaceDetectionResponse(BaseResponse):
    face_count: int
    faces: list[FaceBox] = []
    confidence: float
    quality: ImageQuality


class FaceMatchRequest(ApiModel):
    request_id: Optional[str] = Field(None, max_length=64)
    document_image: ImagePayload
    selfie_image: ImagePayload
    scenario: MockScenario = MockScenario.AUTO


class FaceMatchResponse(BaseResponse):
    similarity: float
    is_match: bool
    reference_threshold: float


class LivenessResponse(BaseResponse):
    liveness_score: float
    is_live: bool
    method: str


# document analysis (Phase 2 OCR)
class AnalyzeImage(ApiModel):
    side: DocumentSide = DocumentSide.FRONT
    image: ImagePayload


class DocumentAnalyzeRequest(ApiModel):
    """One OCR pass per image. Front first; a back image is optional."""

    request_id: Optional[str] = Field(None, max_length=64)
    document_type_hint: Optional[DocumentType] = None
    images: list[AnalyzeImage] = Field(..., min_length=1, max_length=2)
    # Honoured only by the mock engine (tests/demos); the real engine reads the image.
    scenario: MockScenario = MockScenario.AUTO
    # 1.2: also return the recognised text per page (documents with fullText in the registry only).
    include_text: bool = False


class OcrCandidate(ApiModel):
    source: str  # VIZ | MRZ
    value: Optional[str] = None
    status: str  # USABLE | AMBIGUOUS | UNAVAILABLE


class OcrTextLine(ApiModel):
    order: int
    text: str  # as read; Aadhaar numbers are masked even here
    masked_text: str  # other identification numbers and MRZ lines masked as well
    score: float
    box: list[float]  # x0, y0, x1, y1 as fractions of the processed page image


class OcrPageText(ApiModel):
    side: DocumentSide
    lines: list[OcrTextLine] = []


class OcrField(ApiModel):
    name: str
    label: str
    value: Optional[str] = None  # Aadhaar: only ever the masked form (last 4 digits)
    ocr_confidence: float
    extraction_confidence: float
    band: str  # HIGH | MEDIUM | LOW
    validation_status: str  # VALID | INVALID_FORMAT | CHECKSUM_FAILED | MISSING | UNCERTAIN | NOT_APPLICABLE
    validation_code: Optional[str] = None
    required: bool
    sensitivity: str  # PRIMARY_IDENTIFIER | PERSONAL | DOCUMENT_META
    side: Optional[DocumentSide] = None
    canonical_key: str = ""
    status: str = "UNAVAILABLE"  # USABLE | UNAVAILABLE | AMBIGUOUS (descriptive; not a verification outcome)
    source: Optional[str] = None  # OCR | VIZ | MRZ | VIZ_AND_MRZ | DERIVED
    reconciliation: Optional[str] = None  # AGREEMENT | SINGLE_SOURCE_VIZ | SINGLE_SOURCE_MRZ | CONFLICT | UNRESOLVED | UNAVAILABLE
    candidates: list[OcrCandidate] = []
    notes: list[str] = []


class OcrImageQuality(ApiModel):
    width: int
    height: int
    brightness: float
    contrast: float
    sharpness: float
    issues: list[str] = []


class OcrSideReport(ApiModel):
    side: DocumentSide
    quality: OcrImageQuality
    boundary_found: bool
    rotation: int
    preprocessing_steps: list[str]
    line_count: int


class OcrEngineInfo(ApiModel):
    name: str
    version: str
    model: str


class OcrExpiry(ApiModel):
    """Expiry decision for documents with a catalogue expiry rule (driving licence). Carries no date."""
    field: str
    rule: str             # VALID_THROUGH_EXPIRY_DATE: valid up to and including the expiry date
    status: str           # VALID | EXPIRED | UNRESOLVED
    code: str             # EXPIRY_VALID | EXPIRES_TODAY | DOCUMENT_EXPIRED | EXPIRY_NOT_READ | EXPIRY_LOW_CONFIDENCE |
                          # EXPIRY_DATE_INVALID | EXPIRY_DATE_AMBIGUOUS | EXPIRY_UNCERTAIN
    evaluated_on: str     # "today" (yyyy-mm-dd) in time_zone
    time_zone: str


class DocumentAnalyzeResponse(BaseResponse):
    schema_version: str
    catalogue_version: str
    registry_version: str = ""
    field_notes: list[str] = []
    pages: list[OcrPageText] = []
    document_type: Optional[str] = None  # None when unsupported / not recognised
    classification_confidence: float
    recommended_action: str  # PROCEED | MANUAL_REVIEW | RETRY | REJECT (1.1: established expired licence)
    primary_identifier_field: Optional[str] = None
    fields: list[OcrField] = []
    review_reasons: list[str] = []
    retry_reasons: list[str] = []
    reject_reasons: list[str] = []
    expiry: Optional[OcrExpiry] = None
    sides: list[OcrSideReport] = []
    timings: dict[str, int] = {}
    thresholds: dict[str, float] = {}
    engine: OcrEngineInfo


class QualityVersionInfo(ApiModel):
    """Identifies the image-quality assessment so a shadow run can prove it used the same code and thresholds."""
    implementation: str
    config_version: str


class OcrReadiness(ApiModel):
    engine: str
    version: str
    is_mock: bool
    state: str  # READY | INITIALISING | FAILED
    model_files_present: Optional[bool] = None
    error: Optional[str] = None
    catalogue_version: str
    schema_version: str
    max_concurrency: int
    timeout_seconds: float


# service
class LivenessReadiness(ApiModel):
    schema_version: str
    detector: dict
    pad: "PadObservation"
    max_frames: int
    max_frame_bytes: int


class HealthResponse(ApiModel):
    status: str
    service: str
    version: str
    mode: str
    ocr: Optional[OcrReadiness] = None
    quality: Optional[QualityVersionInfo] = None
    liveness: Optional[LivenessReadiness] = None
    face_match: Optional[dict] = None


class CapabilityInfo(ApiModel):
    module: str
    provider: str
    is_mock: bool
    endpoint: str


class ErrorResponse(ApiModel):
    error: str
    message: str
    is_mock: bool = True


# Phase 3 liveness observations
class LivenessAssessRequest(ApiModel):
    request_id: Optional[str] = Field(None, max_length=64)
    frames: list[ImagePayload] = Field(..., min_length=1)
    # Server-issued order of head positions to look for; None = passive assessment only.
    expected_challenge: Optional[list[str]] = Field(None, max_length=4)


class FrameObservationModel(ApiModel):
    index: int
    face_count: int
    detector_score: Optional[float] = None
    face_area_ratio: Optional[float] = None
    centre_offset_x: Optional[float] = None
    centre_offset_y: Optional[float] = None
    yaw_index: Optional[float] = None
    roll_deg: Optional[float] = None
    brightness: Optional[float] = None
    glare_ratio: Optional[float] = None
    sharpness: Optional[float] = None
    eye_openness: Optional[float] = None  # experimental heuristic; None = cannot tell
    issues: list[str] = []
    pad_score: Optional[float] = None  # present only when a verified PAD model produced it


class ChallengeStepModel(ApiModel):
    step: str
    observed: bool
    frames_matched: int


class PadObservation(ApiModel):
    available: bool
    reason: Optional[str] = None
    model_id: Optional[str] = None
    model_version: Optional[str] = None


class LivenessAssessResponse(BaseResponse):
    """Measurements only. There is deliberately no outcome, approval or 'is_live' field: the .NET backend decides."""
    schema_version: str
    detector: dict
    pad: PadObservation
    frames: list[FrameObservationModel]
    challenge_steps: list[ChallengeStepModel] = []
    timings: dict[str, int] = {}
    # Contract-shaped answers about the same frames. Neither is a decision.
    pad_assessment: Optional[PadAssessment] = None
    injection_assessment: Optional[InjectionAssessment] = None


LivenessReadiness.model_rebuild()


# Phase 4 face-match observations
class FaceMatchAssessRequest(ApiModel):
    request_id: Optional[str] = Field(None, max_length=64)
    # One identity document: its type and its captured sides in order. Each document is assessed on its own.
    document_type: str = Field("PASSPORT", max_length=32)
    document_pages: list[ImagePayload] = Field(..., min_length=1, max_length=4)
    # Absent while the applicant is still doing the liveness challenge (portrait extraction only).
    selfie: Optional[ImagePayload] = None


class PortraitObservationModel(ApiModel):
    page_index: int
    decoded: bool
    page_rectified: bool
    rotation_deg: int
    page_width: Optional[int] = None
    page_height: Optional[int] = None
    faces_total: int
    faces_in_photo_region: int
    portrait_found: bool
    detector_score: Optional[float] = None
    face_width_px: Optional[int] = None
    face_height_ratio: Optional[float] = None
    sharpness: Optional[float] = None
    brightness: Optional[float] = None
    glare_ratio: Optional[float] = None
    roll_deg: Optional[float] = None
    issues: list[str] = []
    # The rule used, its version, and where on the rectified upright page the photograph is (fractions: x, y, width, height).
    profile: str = "DEFAULT"
    profile_version: str = ""
    region: Optional[list[float]] = None


class EmbedderObservation(ApiModel):
    available: bool
    reason: Optional[str] = None
    model_id: Optional[str] = None
    model_version: Optional[str] = None


class FaceMatchAssessResponse(BaseResponse):
    """Measurements only. No decision, embedding, landmark or crop field exists: the .NET backend decides.
    ``similarity`` is a cosine similarity in [-1, 1] (not a probability) and is only present when an approved model produced it."""
    schema_version: str
    detector: dict
    embedder: EmbedderObservation
    pages: list[PortraitObservationModel]
    selfie: Optional[FrameObservationModel] = None
    # Hashes of exactly the bytes that were measured, so the caller can refuse a result that belongs to other images.
    document_sha256: list[str] = []
    selfie_sha256: Optional[str] = None
    similarity: Optional[float] = None
    timings: dict[str, int] = {}


# cross-document field consistency (D8 layer CROSS_DOCUMENT)
class CrossDocumentField(ApiModel):
    name: str = Field(..., max_length=64)  # registry field name, as returned by /document/analyze
    value: Optional[str] = Field(None, max_length=1024)
    status: Literal["USABLE", "AMBIGUOUS", "UNAVAILABLE"]  # required: an unstated status is never assumed usable


class CrossDocumentDocument(ApiModel):
    document_ref: str = Field(..., pattern=r"^[A-Za-z0-9_.:\-]{1,64}$")
    document_type: str = Field(..., max_length=32)
    is_mock: bool  # required: from the analysis that produced the fields
    fields: list[CrossDocumentField] = Field(default_factory=list, max_length=40)


class CrossDocumentRequest(ApiModel):
    """The extracted fields of the documents of ONE case."""

    request_id: Optional[str] = Field(None, max_length=64)
    documents: list[CrossDocumentDocument] = Field(..., min_length=1, max_length=10)


class CrossDocumentFieldResult(ApiModel):
    canonical_key: str
    outcome: CheckOutcome
    reasons: list[str]
    compared_document_refs: list[str]
    uncompared_document_refs: list[str]
    explanation: str  # constant wording: never a value


class CrossDocumentResponse(BaseResponse):
    """Consistency between documents. Never evidence that a document is genuine."""

    outcome: CheckOutcome
    reason_category: Optional[ReasonCategory] = None
    explanation: str
    layer: AssuranceLayer
    route_id: str
    route_version: str
    fields: list[CrossDocumentFieldResult] = []
    unsupported_document_refs: list[str] = []
