"""E-KYC processing service (FastAPI).

Phase 1 modules are MOCK providers (synthetic responses, ``isMock: true``). Phase 2 adds real local OCR
(document analysis) using RapidOCR; set EKYC_OCR_ENGINE=mock to use synthetic text instead.
Run with:  python main.py   (or uvicorn main:app)
"""
from __future__ import annotations

import hmac
import logging
import re
from contextlib import asynccontextmanager

import uvicorn
from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse

from app.api.routes import router
from app.common.imaging import InvalidImageError
from app.core.config import settings
from app.core.logging import configure_logging
from app.schemas.programme_contracts import CORRELATION_HEADER, SERVICE_KEY_HEADER, ServiceError, ServiceErrorCode
from modules.image_preprocessing.preprocess import ImageRejected
from modules.ocr.service import OcrUnavailable, get_ocr_service

configure_logging(settings.log_level)
log = logging.getLogger("ekyc.processing")

# Answered without a key: whether the service is up and whether OCR has loaded. Neither takes or returns personal data.
HEALTH_PATHS = frozenset({"/health", "/api/v1/ocr/readiness"})
_CORRELATION = re.compile(r"[A-Za-z0-9._:-]{1,64}")


@asynccontextmanager
async def lifespan(_: FastAPI):
    if not settings.service_key:
        log.warning("no service key configured: " + ("requests are NOT authenticated" if settings.allow_unauthenticated
                                                     else "only health is served"))
    get_ocr_service().start()  # loads local models in the background; never downloads
    yield


app = FastAPI(
    title="E-KYC Processing Service",
    version=settings.version,
    description="Document and face processing APIs. Real local OCR at /api/v1/document/analyze (Phase 2); "
                "all other modules are mocks with simulated outputs (isMock: true).",
    lifespan=lifespan,
)
app.include_router(router)


class BodyLimit:
    """Refuses a body over the limit by counting what arrives: a chunked request declares no length, and a declared one
    proves nothing."""

    def __init__(self, inner):
        self.inner = inner

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http":
            return await self.inner(scope, receive, send)
        length = dict(scope["headers"]).get(b"content-length", b"")
        too_large = length.isdigit() and int(length) > settings.max_request_bytes
        chunks, size = [], 0
        while not too_large:
            message = await receive()
            if message["type"] != "http.request":
                return None  # the caller went away
            chunks.append(message.get("body", b""))
            size += len(chunks[-1])
            too_large = size > settings.max_request_bytes
            if not message.get("more_body", False):
                break
        if too_large:
            response = JSONResponse(status_code=413, content={"error": "PAYLOAD_TOO_LARGE",
                                                              "message": "Request body is too large", "isMock": False})
            return await response(scope, receive, send)
        pending = [{"type": "http.request", "body": b"".join(chunks), "more_body": False}]

        async def replay():
            return pending.pop() if pending else await receive()

        return await self.inner(scope, replay, send)


def _refusal(status: int, code: ServiceErrorCode, message: str, correlation_id: str | None) -> JSONResponse:
    error = ServiceError(code=code, message=message, correlation_id=correlation_id, retryable=False)
    return JSONResponse(status_code=status, content=error.model_dump(by_alias=True, mode="json"))


async def authenticate(request: Request, call_next):
    sent_id = request.headers.get(CORRELATION_HEADER, "")
    correlation_id = sent_id if _CORRELATION.fullmatch(sent_id) else None
    refused = None
    if request.url.path not in HEALTH_PATHS:
        if settings.service_key:
            # Compared as bytes in constant time (a header may hold characters compare_digest refuses as text).
            if not hmac.compare_digest(request.headers.get(SERVICE_KEY_HEADER, "").encode(), settings.service_key.encode()):
                refused = _refusal(401, ServiceErrorCode.UNAUTHENTICATED, "A valid service key is required", correlation_id)
        elif not settings.allow_unauthenticated:
            refused = _refusal(503, ServiceErrorCode.UNAVAILABLE, "No service key is configured", correlation_id)
    if refused is not None:
        log.warning("request refused", extra={"error_code": "UNAUTHENTICATED", "request_id": correlation_id or "-"})
    response = refused if refused is not None else await call_next(request)
    if correlation_id:
        response.headers[CORRELATION_HEADER] = correlation_id
    return response


# The last one added runs first: an unauthenticated body is never read.
app.add_middleware(BodyLimit)
app.middleware("http")(authenticate)


@app.exception_handler(ImageRejected)
async def image_rejected(_: Request, exc: ImageRejected) -> JSONResponse:
    log.info("image rejected", extra={"processing_module": "document_analysis", "error_code": exc.code})
    return JSONResponse(status_code=422, content={"error": "INVALID_IMAGE", "reason": exc.code, "message": str(exc),
                                                  "isMock": get_ocr_service().engine.is_mock})


@app.exception_handler(OcrUnavailable)
async def ocr_unavailable(_: Request, exc: OcrUnavailable) -> JSONResponse:
    log.warning("ocr unavailable", extra={"processing_module": "document_analysis", "error_code": exc.code})
    headers = {"Retry-After": "5"} if exc.status == 503 else None
    return JSONResponse(status_code=exc.status, headers=headers,
                        content={"error": exc.code, "message": str(exc), "isMock": get_ocr_service().engine.is_mock})


@app.exception_handler(InvalidImageError)
async def invalid_image(_: Request, exc: InvalidImageError) -> JSONResponse:
    return JSONResponse(status_code=422, content={"error": "INVALID_IMAGE", "message": str(exc), "isMock": True})


@app.exception_handler(RequestValidationError)
async def invalid_request(_: Request, exc: RequestValidationError) -> JSONResponse:
    # Do not echo the request body back (it contains image data).
    fields = [".".join(str(p) for p in e.get("loc", [])) for e in exc.errors()]
    return JSONResponse(status_code=422, content={"error": "VALIDATION_ERROR",
                                                  "message": f"Invalid fields: {', '.join(fields)}", "isMock": True})


@app.exception_handler(Exception)
async def unhandled(_: Request, exc: Exception) -> JSONResponse:
    # Type only: exception messages/tracebacks could carry recognised text.
    log.error("unhandled error", extra={"error_code": type(exc).__name__})
    return JSONResponse(status_code=500, content={"error": "INTERNAL_ERROR", "message": "Processing failed", "isMock": True})


if __name__ == "__main__":
    uvicorn.run("main:app", host=settings.host, port=settings.port, log_level=settings.log_level.lower())
