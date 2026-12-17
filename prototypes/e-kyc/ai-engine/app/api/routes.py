"""HTTP routes for the processing service.

Text reading, image quality, face detection for the liveness challenge and cross-document comparison run locally.
None of them is an approved verification method. The older module endpoints (including /api/v1/document/ocr) are
simulated and exist for compatibility; GET /api/v1/capabilities says which answers are simulated.
"""
from __future__ import annotations

import asyncio
import base64
import binascii
import hashlib
import logging
import time
from typing import Callable, TypeVar

from fastapi import APIRouter, Depends, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import ValidationError

from app.common.imaging import QUALITY_IMPLEMENTATION_VERSION, quality_config_version
from app.core.config import settings
from app.schemas.contracts import (
    BaseResponse,
    CapabilityInfo,
    CaptureCheckRequest,
    CaptureCheckResponse,
    CrossDocumentFieldResult,
    CrossDocumentRequest,
    CrossDocumentResponse,
    DocumentClassificationResponse,
    DocumentDetectionResponse,
    DocumentAnalyzeRequest,
    DocumentAnalyzeResponse,
    DocumentImageRequest,
    OcrCandidate,
    OcrEngineInfo,
    OcrExpiry,
    OcrPageText,
    OcrTextLine,
    OcrField,
    OcrImageQuality,
    OcrReadiness,
    QualityVersionInfo,
    LivenessAssessRequest,
    LivenessAssessResponse,
    LivenessReadiness,
    FrameObservationModel,
    ChallengeStepModel,
    PadObservation,
    OcrSideReport,
    ProcessingStatus,
    FaceDetectionResponse,
    FaceMatchRequest,
    FaceMatchResponse,
    FraudDetectionResponse,
    HealthResponse,
    LivenessResponse,
    MrzResponse,
    OcrResponse,
    QrBarcodeResponse,
    SingleImageRequest,
)
from modules.capture_check import check_document, check_selfie
from modules.cross_document import compare as cross_document
from modules.document_validation.expiry import today_in
from modules.image_preprocessing.preprocess import ImageRejected, PreprocessOptions
from modules.ocr.pipeline import AnalysisResult, SideInput, analyse
from modules.ocr.service import OcrService, OcrUnavailable, get_ocr_service
from modules.liveness.engine import DETECTOR_ID, SCHEMA as LIVENESS_SCHEMA, STEPS, DetectorUnavailable, decode_frame, evaluate_challenge, get_engine
from modules.injection.detector import CaptureFrame, assess_injection
from modules.liveness.pad import assess_pad, get_pad
from modules.face_match.embedder import cosine_similarity, get_embedder
from modules.face_match.portrait import SCHEMA as FACE_MATCH_SCHEMA, locate_portrait
from app.schemas.contracts import EmbedderObservation, FaceMatchAssessRequest, FaceMatchAssessResponse, PortraitObservationModel
from modules.registry import Providers, get_providers

log = logging.getLogger("ekyc.processing")
router = APIRouter()
v1 = APIRouter(prefix="/api/v1")

T = TypeVar("T", bound=BaseResponse)

_ENDPOINTS = {
    "document_detection": "/api/v1/document/detect",
    "document_classification": "/api/v1/document/classify",
    "ocr": "/api/v1/document/ocr",
    "document_analysis": "/api/v1/document/analyze",
    "mrz": "/api/v1/document/mrz",
    "qr_barcode": "/api/v1/document/qr",
    "fraud_detection": "/api/v1/document/fraud",
    "face_detection": "/api/v1/face/detect",
    "face_matching": "/api/v1/face/match",
    "liveness": "/api/v1/face/liveness",
}


async def _run(module: str, request_id: str | None, fn: Callable[[], T]) -> T:
    started = time.perf_counter()
    result = fn()
    if settings.simulated_latency_ms > 0:
        await asyncio.sleep(settings.simulated_latency_ms / 1000)
    result.processing_time_ms = int((time.perf_counter() - started) * 1000)
    # Log only metadata, never extracted values or image bytes.
    log.info("processed", extra={"processing_module": module, "request_id": request_id or "-",
                                 "status": result.status.value, "duration_ms": result.processing_time_ms})
    return result


def _face_match_readiness() -> dict:
    _, st = get_embedder()
    return {"schemaVersion": FACE_MATCH_SCHEMA, "detector": get_engine().readiness(),
            "embedder": {"available": st.available, "reason": st.reason}, "maxConcurrency": settings.face_match_max_concurrency,
            "timeoutSeconds": settings.face_match_timeout_seconds}


@router.get("/health", response_model=HealthResponse, tags=["service"])
def health(ocr: OcrService = Depends(get_ocr_service)) -> HealthResponse:
    # The service is healthy while OCR initialises; readiness is reported separately in "ocr.state".
    mode = "MOCK" if ocr.engine.is_mock else "MIXED (no method is approved; /api/v1/capabilities lists what is simulated)"
    return HealthResponse(status="Healthy", service=settings.service_name, version=settings.version, mode=mode,
                          ocr=OcrReadiness(**ocr.readiness()),
                          quality=QualityVersionInfo(implementation=QUALITY_IMPLEMENTATION_VERSION, config_version=quality_config_version()),
                          liveness=_liveness_readiness(), face_match=_face_match_readiness())


@v1.get("/ocr/readiness", response_model=OcrReadiness, tags=["service"])
def ocr_readiness(ocr: OcrService = Depends(get_ocr_service)):
    from fastapi.responses import JSONResponse

    body = OcrReadiness(**ocr.readiness())
    return JSONResponse(status_code=200 if body.state == "READY" else 503, content=body.model_dump(by_alias=True))


@v1.get("/capabilities", response_model=list[CapabilityInfo], tags=["service"])
def capabilities(p: Providers = Depends(get_providers), ocr: OcrService = Depends(get_ocr_service)) -> list[CapabilityInfo]:
    caps = [CapabilityInfo(module=m, provider=name, is_mock=name == "mock", endpoint=_ENDPOINTS[m])
            for m, name in p.describe().items()]
    caps.append(CapabilityInfo(module="document_analysis", provider=ocr.engine.name, is_mock=ocr.engine.is_mock,
                               endpoint=_ENDPOINTS["document_analysis"]))
    return caps


@v1.get("/document/types", tags=["document"])
def document_types(ocr: OcrService = Depends(get_ocr_service)) -> dict:
    """Read-only view of the versioned document catalogue (no patterns, no examples)."""
    cat = ocr.catalogue
    return {
        "version": cat.version,
        "thresholds": {"high": cat.high, "low": cat.low},
        "documents": [
            {"id": d.id, "displayName": d.display_name, "primaryIdentifier": d.primary_identifier,
             "fields": [{"name": f.name, "label": f.label, "type": f.type, "required": f.required,
                         "sensitivity": f.sensitivity, "validator": f.validator} for f in d.fields],
             "expiry": ({"field": d.expiry.field, "rule": d.expiry.rule, "onExpired": d.expiry.on_expired}
                        if d.expiry else None)}
            for d in cat.documents.values()
        ],
    }


_STATUS = {"PROCEED": ProcessingStatus.SUCCESS, "MANUAL_REVIEW": ProcessingStatus.LOW_CONFIDENCE,
           "RETRY": ProcessingStatus.FAILED, "REJECT": ProcessingStatus.FAILED}


def _to_response(r: AnalysisResult) -> DocumentAnalyzeResponse:
    return DocumentAnalyzeResponse(
        status=_STATUS[r.recommended_action], is_mock=r.is_mock, provider=r.engine["name"],
        processing_time_ms=r.timings.get("totalMs", 0), warnings=r.warnings,
        schema_version=r.schema_version, catalogue_version=r.catalogue_version, document_type=r.document_type,
        classification_confidence=r.classification_confidence, recommended_action=r.recommended_action,
        primary_identifier_field=r.primary_identifier_field,
        fields=[OcrField(name=f.name, label=f.label, value=f.value, ocr_confidence=f.ocr_confidence,
                         extraction_confidence=f.extraction_confidence, band=f.band,
                         validation_status=f.validation_status, validation_code=f.validation_code,
                         required=f.required, sensitivity=f.sensitivity, side=f.side, canonical_key=f.canonical_key,
                         status=f.status, source=f.source, reconciliation=f.reconciliation, notes=f.notes,
                         candidates=[OcrCandidate(**c) for c in f.candidates]) for f in r.fields],
        registry_version=r.registry_version, field_notes=r.field_notes,
        pages=[OcrPageText(side=p.side, lines=[OcrTextLine(order=t.order, text=t.text, masked_text=t.masked_text,
                                                           score=t.score, box=list(t.box)) for t in p.lines])
               for p in r.pages],
        review_reasons=r.review_reasons, retry_reasons=r.retry_reasons, reject_reasons=r.reject_reasons,
        expiry=OcrExpiry(**r.expiry) if r.expiry else None,
        sides=[OcrSideReport(side=s.side, quality=OcrImageQuality(**vars(s.quality)), boundary_found=s.boundary_found,
                             rotation=s.rotation, preprocessing_steps=s.preprocessing_steps, line_count=s.line_count)
               for s in r.sides],
        timings=r.timings, thresholds=r.thresholds, engine=OcrEngineInfo(**r.engine),
    )


def _decode_b64(content: str) -> bytes:
    try:
        return base64.b64decode(content, validate=True)
    except (binascii.Error, ValueError) as exc:
        raise ImageRejected("INVALID_BASE64", "Image is not valid base64") from exc


@v1.post("/document/analyze", response_model=DocumentAnalyzeResponse, tags=["document"])
async def analyze_document(req: DocumentAnalyzeRequest, ocr: OcrService = Depends(get_ocr_service)):
    """Real OCR + document-specific field extraction (Phase 2). Values are not verified with any issuer."""
    sides = [img.side for img in req.images]
    if len(set(sides)) != len(sides):
        raise ImageRejected("DUPLICATE_SIDE", "Each side may be sent only once")
    inputs = sorted((SideInput(img.side.value, _decode_b64(img.image.content_base64)) for img in req.images),
                    key=lambda i: i.side != "FRONT")
    hint = req.document_type_hint.value if req.document_type_hint and req.document_type_hint.value != "UNKNOWN" else None
    opts = PreprocessOptions(max_bytes=settings.max_image_bytes)
    tz = settings.document_time_zone
    today = today_in(tz)  # date-only, in the configured zone; fixed before OCR so one request has one "today"
    result = await ocr.run(lambda: analyse(inputs, ocr.engine, ocr.catalogue, hint=hint, scenario=req.scenario.value,
                                           opts=opts, today=today, time_zone=tz,
                                           include_text=req.include_text))
    log.info("analyze completed", extra={"processing_module": "document_analysis", "request_id": req.request_id or "-",
                                         "status": result.recommended_action, "duration_ms": result.timings.get("totalMs", 0)})
    return _to_response(result)


@v1.post("/capture/check", response_model=CaptureCheckResponse, tags=["capture"])
async def capture_check(req: CaptureCheckRequest, ocr: OcrService = Depends(get_ocr_service)):
    """Whether one camera frame is good enough to capture automatically. Stores and returns nothing about its content."""
    raw = _decode_b64(req.image.content_base64)
    if len(raw) > settings.max_image_bytes:
        raise ImageRejected("IMAGE_TOO_LARGE", "The image exceeds the size limit")
    if req.kind == "SELFIE":
        try:
            image = decode_frame(raw)
        except Exception as exc:  # noqa: BLE001
            raise ImageRejected("SELFIE_UNDECODABLE", "The image could not be decoded") from exc
        try:
            async with _face_match_slots:
                result = await asyncio.wait_for(asyncio.to_thread(check_selfie, image, get_engine()),
                                                timeout=settings.liveness_timeout_seconds)
        except asyncio.TimeoutError as exc:
            raise OcrUnavailable("CAPTURE_CHECK_TIMEOUT", "The check timed out", 503) from exc
        except DetectorUnavailable as exc:
            raise OcrUnavailable(exc.code, "The face detector is not available", 503) from exc
    else:
        expected = req.document_type if req.document_type in ocr.catalogue.documents else None
        opts = PreprocessOptions(max_bytes=settings.max_image_bytes)
        result = await ocr.run(lambda: check_document(raw, ocr.engine, ocr.catalogue, expected_type=expected,
                                                      primary_side=req.primary_side, opts=opts))
    log.info("capture checked", extra={"processing_module": "capture_check", "request_id": req.request_id or "-",
                                       "status": "READY" if result.ready else "NOT_READY"})
    return CaptureCheckResponse(ready=result.ready, issues=result.issues, detected_type=result.detected_type)


@v1.post("/document/detect", response_model=DocumentDetectionResponse, response_model_by_alias=True, tags=["document"])
async def detect_document(req: DocumentImageRequest, p: Providers = Depends(get_providers)):
    return await _run("document_detection", req.request_id, lambda: p.document_detection.detect(req))


@v1.post("/document/classify", response_model=DocumentClassificationResponse, tags=["document"])
async def classify_document(req: DocumentImageRequest, p: Providers = Depends(get_providers),
                            ocr: OcrService = Depends(get_ocr_service)):
    if getattr(p.document_classification, "uses_ocr", False) and not ocr.engine.is_mock:
        started = time.perf_counter()
        result = await ocr.run(lambda: p.document_classification.classify(req))  # off the event loop, bounded, timed out
        result.processing_time_ms = int((time.perf_counter() - started) * 1000)
        log.info("processed", extra={"processing_module": "document_classification", "request_id": req.request_id or "-",
                                     "status": result.status.value, "duration_ms": result.processing_time_ms})
        return result
    return await _run("document_classification", req.request_id, lambda: p.document_classification.classify(req))


@v1.post("/document/identify", tags=["document"], include_in_schema=True)
async def identify_document(request: Request, ocr: OcrService = Depends(get_ocr_service)):
    """identify/1: which document, which page, and may it be used on this route. Additive; takes no applicant hint.

    The body is read raw so that the signature covers exactly the bytes received. A refusal is a protocol error, not an
    identification outcome. Not an approved verification method; the .NET service decides what the answer means.
    """
    from app.core import config as _config
    from app.schemas.identification import IdentifyRequest, PageOrderPolicy
    from modules.identification.security import IdentifyRefused, verify_request
    from modules.identification.service import check_request, identify

    current = _config.settings

    def refused(status: int, code: str, message: str) -> JSONResponse:
        return JSONResponse(status_code=status, content={"error": code, "message": message, "isMock": ocr.engine.is_mock})

    raw_body = await request.body()
    try:
        nonce = verify_request(service_key=current.service_key, freshness_seconds=current.identify_freshness_seconds,
                               cache_entries=current.identify_nonce_cache_entries, method=request.method,
                               path=request.url.path, headers=request.headers, body=raw_body)
        try:
            req = IdentifyRequest.model_validate_json(raw_body)
        except ValidationError as exc:
            # Field names only: the body holds image data.
            fields = sorted({".".join(str(p) for p in e.get("loc", [])) for e in exc.errors()})
            return refused(422, "VALIDATION_ERROR", f"Invalid fields: {', '.join(fields)}")
        if req.page_order_policy is not PageOrderPolicy.PRIMARY_FIRST:
            raise IdentifyRefused(422, "PAGE_ORDER_POLICY_NOT_SUPPORTED", "Only PRIMARY_FIRST is supported")
        image = check_request(req, current.max_image_bytes)
    except IdentifyRefused as exc:
        return refused(exc.status, exc.code, str(exc))
    response = await ocr.run(lambda: identify(req, image, ocr, current, nonce))
    log.info("identified", extra={"processing_module": "document_identification", "request_id": req.request_id,
                                  "status": response.outcome.value})
    return JSONResponse(content=response.model_dump(by_alias=True, mode="json"))


@v1.post("/document/ocr", response_model=OcrResponse, tags=["document"])
async def ocr(req: DocumentImageRequest, p: Providers = Depends(get_providers)):
    return await _run("ocr", req.request_id, lambda: p.ocr.extract(req))


@v1.post("/document/mrz", response_model=MrzResponse, tags=["document"])
async def mrz(req: DocumentImageRequest, p: Providers = Depends(get_providers)):
    return await _run("mrz", req.request_id, lambda: p.mrz.read(req))


@v1.post("/document/qr", response_model=QrBarcodeResponse, tags=["document"])
async def qr(req: DocumentImageRequest, p: Providers = Depends(get_providers)):
    return await _run("qr_barcode", req.request_id, lambda: p.qr_barcode.read(req))


@v1.post("/document/fraud", response_model=FraudDetectionResponse, tags=["document"])
async def fraud(req: DocumentImageRequest, p: Providers = Depends(get_providers)):
    return await _run("fraud_detection", req.request_id, lambda: p.fraud_detection.analyse(req))


@v1.post("/face/detect", response_model=FaceDetectionResponse, tags=["face"])
async def detect_face(req: SingleImageRequest, p: Providers = Depends(get_providers)):
    return await _run("face_detection", req.request_id, lambda: p.face_detection.detect(req))


@v1.post("/face/match", response_model=FaceMatchResponse, tags=["face"])
async def match_face(req: FaceMatchRequest, p: Providers = Depends(get_providers)):
    return await _run("face_matching", req.request_id, lambda: p.face_matching.match(req))


@v1.post("/face/liveness", response_model=LivenessResponse, tags=["face"])
async def liveness(req: SingleImageRequest, p: Providers = Depends(get_providers)):
    return await _run("liveness", req.request_id, lambda: p.liveness.check(req))


@v1.post("/document/cross-check", response_model=CrossDocumentResponse, tags=["document"])
async def cross_check(req: CrossDocumentRequest):
    """Compare already-extracted fields of one case's documents. No images, no OCR, nothing stored; never authenticity."""
    started = time.perf_counter()
    documents = [cross_document.DocumentInput(
        d.document_ref, d.document_type,
        tuple(cross_document.FieldInput(f.name, f.value, f.status) for f in d.fields), d.is_mock) for d in req.documents]
    try:
        r = cross_document.compare_documents(documents)
    except ValueError as exc:  # duplicate reference or unknown field; the handler reports the location only
        raise RequestValidationError([{"loc": ("body", "documents"), "msg": str(exc), "type": "value_error"}]) from exc
    total = int((time.perf_counter() - started) * 1000)
    log.info("cross-document compared", extra={"processing_module": "cross_document", "request_id": req.request_id or "-",
                                               "status": r.outcome.value, "duration_ms": total})
    return CrossDocumentResponse(
        status=ProcessingStatus.SUCCESS, is_mock=r.simulated, provider=cross_document.PROVIDER, processing_time_ms=total,
        outcome=r.outcome, reason_category=r.reason_category, explanation=r.explanation, layer=cross_document.LAYER,
        route_id=cross_document.ROUTE_ID, route_version=cross_document.ROUTE_VERSION,
        fields=[CrossDocumentFieldResult(canonical_key=f.canonical_key, outcome=f.outcome, reasons=list(f.reasons),
                                         compared_document_refs=list(f.compared_refs),
                                         uncompared_document_refs=list(f.uncompared_refs), explanation=f.explanation)
                for f in r.fields],
        unsupported_document_refs=list(r.unsupported_refs))


router.include_router(v1)


# Phase 3 liveness observations
def _pad_status() -> PadObservation:
    _, st = get_pad()
    return PadObservation(available=st.available, reason=st.reason, model_id=st.model_id, model_version=st.model_version)


def _liveness_readiness() -> LivenessReadiness:
    return LivenessReadiness(schema_version=LIVENESS_SCHEMA, detector=get_engine().readiness(), pad=_pad_status(),
                             max_frames=settings.liveness_max_frames, max_frame_bytes=settings.liveness_max_frame_bytes)


_liveness_slots = asyncio.Semaphore(max(1, settings.liveness_max_concurrency))


def _assess_frames(frames: list[bytes], expected: list[str] | None, pad_model) -> tuple[list, list, dict]:
    engine = get_engine()
    t0 = time.perf_counter()
    observations = []
    for raw in frames:
        try:
            img = decode_frame(raw)
        except Exception as exc:  # noqa: BLE001
            raise ImageRejected("FRAME_UNDECODABLE", "A frame could not be decoded") from exc
        if img.width < 64 or img.height < 64:
            raise ImageRejected("FRAME_TOO_SMALL", "A frame is smaller than 64x64")
        observations.append(engine.analyse(img, with_crop=pad_model is not None))
    t1 = time.perf_counter()
    pad_scores: list[float | None] = []
    for o in observations:
        pad_scores.append(round(float(pad_model.bona_fide_score(o.crop_bgr)), 4) if pad_model is not None and o.usable and o.crop_bgr is not None else None)
        o.crop_bgr = None  # never leave this function
    steps = evaluate_challenge(observations, expected) if expected else []
    return observations, steps, {"detectMs": int((t1 - t0) * 1000), "padMs": int((time.perf_counter() - t1) * 1000), "pad": pad_scores}


@v1.post("/liveness/assess", response_model=LivenessAssessResponse, tags=["liveness"])
async def liveness_assess(req: LivenessAssessRequest):
    """Measurements for liveness (face, framing, pose, quality, optional PAD score). Never an outcome: .NET decides."""
    if len(req.frames) > settings.liveness_max_frames:
        raise ImageRejected("TOO_MANY_FRAMES", f"At most {settings.liveness_max_frames} frames are accepted")
    if req.expected_challenge is not None and (not req.expected_challenge or any(s not in STEPS for s in req.expected_challenge)):
        raise ImageRejected("INVALID_CHALLENGE", "Unknown challenge step")
    frames = []
    for f in req.frames:
        raw = _decode_b64(f.content_base64)
        if len(raw) > settings.liveness_max_frame_bytes:
            raise ImageRejected("FRAME_TOO_LARGE", f"A frame exceeds {settings.liveness_max_frame_bytes} bytes")
        frames.append(raw)
    pad_model, _ = get_pad()
    started = time.perf_counter()
    try:
        async with _liveness_slots:
            obs, steps, meta = await asyncio.wait_for(asyncio.to_thread(_assess_frames, frames, req.expected_challenge, pad_model),
                                                      timeout=settings.liveness_timeout_seconds)
    except asyncio.TimeoutError as exc:
        raise OcrUnavailable("LIVENESS_TIMEOUT", "Liveness measurement timed out", 503) from exc
    except DetectorUnavailable as exc:
        raise OcrUnavailable(exc.code, "The face detector is not available", 503) from exc
    pads = meta.pop("pad")
    total = int((time.perf_counter() - started) * 1000)
    log.info("liveness measured", extra={"processing_module": "liveness", "request_id": req.request_id or "-", "status": "SUCCESS",
                                         "duration_ms": total})
    models = [FrameObservationModel(index=i, face_count=o.face_count, detector_score=o.detector_score, face_area_ratio=o.face_area_ratio,
                                    centre_offset_x=o.centre_offset_x, centre_offset_y=o.centre_offset_y, yaw_index=o.yaw_index,
                                    roll_deg=o.roll_deg, brightness=o.brightness, glare_ratio=o.glare_ratio, sharpness=o.sharpness,
                                    eye_openness=o.eye_openness, issues=o.issues, pad_score=pads[i]) for i, o in enumerate(obs)]
    return LivenessAssessResponse(
        status=ProcessingStatus.SUCCESS, is_mock=False, provider=DETECTOR_ID, processing_time_ms=total,
        schema_version=LIVENESS_SCHEMA, detector=get_engine().readiness(), pad=_pad_status(), frames=models,
        challenge_steps=[ChallengeStepModel(step=s.step, observed=s.observed, frames_matched=s.frames_matched) for s in steps],
        timings={**meta, "totalMs": total},
        # Contract-shaped answers. No PAD provider is approved, so this says unavailable (or simulated in synthetic test mode).
        pad_assessment=assess_pad(None),
        # Repeated frames can only be looked for across a sequence; the streamed challenge sends one frame at a time.
        injection_assessment=assess_injection([CaptureFrame(f) for f in frames]) if len(frames) > 1 else None)


# Phase 4 passport portrait + selfie measurements
_face_match_slots = asyncio.Semaphore(max(1, settings.face_match_max_concurrency))


def _measure_face_match(document_type: str, page_raws: list[bytes], selfie_raw: bytes | None):
    t0 = time.perf_counter()
    pages = [locate_portrait(raw, document_type) for raw in page_raws]
    t1 = time.perf_counter()
    selfie = None
    if selfie_raw is not None:
        try:
            img = decode_frame(selfie_raw)
        except Exception as exc:  # noqa: BLE001
            raise ImageRejected("SELFIE_UNDECODABLE", "The selfie could not be decoded") from exc
        if img.width < 64 or img.height < 64:
            raise ImageRejected("SELFIE_TOO_SMALL", "The selfie is smaller than 64x64")
        selfie = get_engine().analyse(img, with_crop=True)
    t2 = time.perf_counter()
    similarity = None
    model, _ = get_embedder()
    found = [p for p in pages if p.portrait_found and not p.issues]
    # Compared only when there is exactly one clean portrait and one clean selfie face; otherwise there is no number.
    if model is not None and found and selfie is not None and selfie.face_count == 1 and not selfie.issues \
            and found[0].crop_bgr is not None and selfie.crop_bgr is not None:
        similarity = cosine_similarity(model, found[0].crop_bgr, selfie.crop_bgr)
    return pages, selfie, similarity, {"portraitMs": int((t1 - t0) * 1000), "selfieMs": int((t2 - t1) * 1000)}


@v1.post("/facematch/assess", response_model=FaceMatchAssessResponse, tags=["facematch"])
async def facematch_assess(req: FaceMatchAssessRequest):
    """Locate one document's portrait, measure the selfie and, if an approved model exists, report their similarity.
    Never a match decision: .NET decides."""
    page_raws = []
    for p in req.document_pages:
        raw = _decode_b64(p.content_base64)
        if len(raw) > settings.face_match_max_image_bytes:
            raise ImageRejected("IMAGE_TOO_LARGE", "A document image exceeds the size limit")
        page_raws.append(raw)
    selfie_raw = _decode_b64(req.selfie.content_base64) if req.selfie else None
    if selfie_raw is not None and len(selfie_raw) > settings.face_match_max_image_bytes:
        raise ImageRejected("IMAGE_TOO_LARGE", "The selfie exceeds the size limit")
    started = time.perf_counter()
    try:
        async with _face_match_slots:
            pages, selfie, similarity, meta = await asyncio.wait_for(
                asyncio.to_thread(_measure_face_match, req.document_type.upper(), page_raws, selfie_raw),
                timeout=settings.face_match_timeout_seconds)
    except asyncio.TimeoutError as exc:
        raise OcrUnavailable("FACE_MATCH_TIMEOUT", "Face measurement timed out", 503) from exc
    except DetectorUnavailable as exc:
        raise OcrUnavailable(exc.code, "The face detector is not available", 503) from exc
    _, emb = get_embedder()
    total = int((time.perf_counter() - started) * 1000)
    log.info("face-match measured", extra={"processing_module": "facematch", "request_id": req.request_id or "-", "status": "SUCCESS",
                                           "duration_ms": total})
    page_models = [PortraitObservationModel(page_index=i, decoded=o.decoded, page_rectified=o.page_rectified, rotation_deg=o.rotation_deg,
                                            page_width=o.page_width, page_height=o.page_height, faces_total=o.faces_total,
                                            faces_in_photo_region=o.faces_in_photo_region, portrait_found=o.portrait_found,
                                            detector_score=o.detector_score, face_width_px=o.face_width_px, face_height_ratio=o.face_height_ratio,
                                            sharpness=o.sharpness, brightness=o.brightness, glare_ratio=o.glare_ratio, roll_deg=o.roll_deg,
                                            issues=o.issues, profile=o.profile, profile_version=o.profile_version,
                                            region=None if o.region is None else list(o.region)) for i, o in enumerate(pages)]
    s = selfie
    selfie_model = None if s is None else FrameObservationModel(
        index=0, face_count=s.face_count, detector_score=s.detector_score, face_area_ratio=s.face_area_ratio,
        centre_offset_x=s.centre_offset_x, centre_offset_y=s.centre_offset_y, yaw_index=s.yaw_index,
        roll_deg=s.roll_deg, brightness=s.brightness, glare_ratio=s.glare_ratio, sharpness=s.sharpness, issues=s.issues)
    return FaceMatchAssessResponse(
        status=ProcessingStatus.SUCCESS, is_mock=False, provider=DETECTOR_ID, processing_time_ms=total, schema_version=FACE_MATCH_SCHEMA,
        detector=get_engine().readiness(),
        embedder=EmbedderObservation(available=emb.available, reason=emb.reason, model_id=emb.model_id, model_version=emb.model_version),
        pages=page_models, selfie=selfie_model, similarity=similarity,
        document_sha256=[hashlib.sha256(r).hexdigest() for r in page_raws],
        selfie_sha256=hashlib.sha256(selfie_raw).hexdigest() if selfie_raw is not None else None,
        timings={**meta, "totalMs": total})
