"""OCR service: engine lifecycle, readiness, bounded concurrency and timeouts.

* The engine initialises in a background thread at start-up, so /health answers at once and reports
  INITIALISING until the models are loaded and warmed up. Nothing is downloaded.
* At most ``max_concurrency`` analyses run at a time, each in a worker thread (the event loop never blocks).
  A request that cannot get a slot within ``queue_timeout`` gets OCR_BUSY (503).
* A request that exceeds ``timeout`` gets OCR_TIMEOUT (504). Its worker thread cannot be killed, so its slot is
  released only when the thread finishes: overload never exceeds the configured concurrency.
"""
from __future__ import annotations

import asyncio
import threading
from typing import Callable, Optional, TypeVar

from modules.catalogue import Catalogue, load_catalogue
from modules.ocr.engines import MockOcrEngine, OcrEngine, RapidOcrEngine, check_rapidocr_models
from modules.ocr.pipeline import SCHEMA_VERSION

T = TypeVar("T")


class OcrUnavailable(RuntimeError):
    def __init__(self, code: str, message: str, status: int):
        super().__init__(message)
        self.code, self.status = code, status


def create_engine(name: str, *, threads: int, pool_size: int, det_limit_side: int) -> OcrEngine:
    if name == "rapidocr":
        return RapidOcrEngine(threads=threads, pool_size=pool_size, det_limit_side=det_limit_side)
    if name == "mock":
        return MockOcrEngine()
    raise RuntimeError(f"Unknown OCR engine '{name}' (expected rapidocr or mock)")


class OcrService:
    def __init__(self, engine: OcrEngine, catalogue: Catalogue, *, max_concurrency: int, timeout: float,
                 queue_timeout: float):
        self.engine, self.catalogue = engine, catalogue
        self.max_concurrency, self.timeout, self.queue_timeout = max_concurrency, timeout, queue_timeout
        # A thread-level semaphore: independent of any event loop, released by the worker thread itself.
        self._slots = threading.BoundedSemaphore(max_concurrency)
        self._init_thread: Optional[threading.Thread] = None
        self._started = threading.Event()

    # lifecycle
    def start(self) -> None:
        """Begin initialisation in the background (idempotent)."""
        if self._started.is_set():
            return
        self._started.set()
        self._init_thread = threading.Thread(target=self.engine.initialise, name="ocr-init", daemon=True)
        self._init_thread.start()

    def wait_ready(self, timeout: float) -> bool:
        if self._init_thread:
            self._init_thread.join(timeout)
        return self.engine.ready

    @property
    def state(self) -> str:
        if self.engine.ready:
            return "READY"
        return "FAILED" if getattr(self.engine, "error", None) else "INITIALISING"

    def readiness(self) -> dict:
        models = None
        if not self.engine.is_mock:
            try:
                models = all(check_rapidocr_models().values())
            except ImportError:
                models = False
        return {
            "engine": self.engine.name, "version": self.engine.version, "is_mock": self.engine.is_mock,
            "state": self.state, "model_files_present": models, "error": getattr(self.engine, "error", None),
            "catalogue_version": self.catalogue.version, "schema_version": SCHEMA_VERSION,
            "max_concurrency": self.max_concurrency, "timeout_seconds": self.timeout,
        }

    # execution
    async def run(self, fn: Callable[[], T]) -> T:
        if not self.engine.ready:
            if self.state == "FAILED":
                raise OcrUnavailable("OCR_ENGINE_FAILED", "OCR engine failed to initialise; run the setup step", 503)
            raise OcrUnavailable("OCR_NOT_READY", "OCR engine is still initialising; retry shortly", 503)
        acquiring = asyncio.ensure_future(asyncio.to_thread(self._slots.acquire, True, self.queue_timeout))
        try:
            acquired = await asyncio.shield(acquiring)
        except asyncio.CancelledError:
            # Client went away while queued: give the slot back if the acquire still succeeds.
            acquiring.add_done_callback(lambda f: f.result() and self._slots.release())
            raise
        if not acquired:
            raise OcrUnavailable("OCR_BUSY", "OCR capacity is in use; retry shortly", 503)

        def work() -> T:
            try:
                return fn()
            finally:
                self._slots.release()

        task = asyncio.ensure_future(asyncio.to_thread(work))
        try:
            return await asyncio.wait_for(asyncio.shield(task), self.timeout)
        except (asyncio.TimeoutError, TimeoutError):
            raise OcrUnavailable("OCR_TIMEOUT", "OCR did not finish in time", 504) from None


_service: Optional[OcrService] = None
_lock = threading.Lock()


def get_ocr_service() -> OcrService:
    global _service
    with _lock:
        if _service is None:
            from app.core.config import settings

            engine = create_engine(settings.ocr_engine, threads=settings.ocr_threads,
                                   pool_size=settings.ocr_max_concurrency, det_limit_side=settings.ocr_det_limit_side)
            _service = OcrService(engine, load_catalogue(), max_concurrency=settings.ocr_max_concurrency,
                                  timeout=settings.ocr_timeout_seconds, queue_timeout=settings.ocr_queue_timeout_seconds)
        return _service


def set_ocr_service(service: Optional[OcrService]) -> None:
    """Test hook: replace the process-wide service."""
    global _service
    with _lock:
        _service = service
