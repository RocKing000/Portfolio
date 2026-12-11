"""E-KYC processing service (FastAPI).

Phase 1 modules are MOCK providers (synthetic responses, ``isMock: true``). Phase 2 adds real local OCR
(document analysis) using RapidOCR; set EKYC_OCR_ENGINE=mock to use synthetic text instead.
Run with:  python main.py   (or uvicorn main:app)
"""
from __future__ import annotations

import logging
from contextlib import asynccontextmanager

import uvicorn
from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse

from app.api.routes import router
from app.common.imaging import InvalidImageError
from app.core.config import settings
from app.core.logging import configure_logging
from modules.image_preprocessing.preprocess import ImageRejected
from modules.ocr.service import OcrUnavailable, get_ocr_service

configure_logging(settings.log_level)
log = logging.getLogger("ekyc.processing")

@asynccontextmanager
async def lifespan(_: FastAPI):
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


@app.middleware("http")
async def limit_body(request: Request, call_next):
    length = request.headers.get("content-length")
    if length and length.isdigit() and int(length) > settings.max_request_bytes:
        return JSONResponse(status_code=413, content={"error": "PAYLOAD_TOO_LARGE",
                                                      "message": "Request body is too large", "isMock": False})
    return await call_next(request)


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
