"""OCR engines behind one interface.

``RapidOcrEngine`` runs PP-OCR detection/orientation/recognition models on ONNX Runtime (CPU, local, offline).
``MockOcrEngine`` returns synthetic text lines without reading the image; it exists for tests and demos and
always marks results ``isMock``.

Neither engine logs recognised text.
"""
from __future__ import annotations

import logging
import queue
import threading
import time
from dataclasses import dataclass, field
from importlib import metadata
from pathlib import Path
from typing import Optional, Protocol

import numpy as np

log = logging.getLogger("ekyc.ocr")


@dataclass(frozen=True)
class OcrLine:
    text: str
    score: float
    x0: float
    y0: float
    x1: float
    y1: float

    @property
    def cy(self) -> float:
        return (self.y0 + self.y1) / 2

    @property
    def height(self) -> float:
        return self.y1 - self.y0


@dataclass
class OcrOutput:
    lines: list[OcrLine]
    duration_ms: int
    detail_ms: dict[str, int] = field(default_factory=dict)


class EngineNotReady(RuntimeError):
    pass


class OcrEngine(Protocol):
    name: str
    version: str
    model: str
    is_mock: bool

    def initialise(self) -> None: ...

    @property
    def ready(self) -> bool: ...

    def recognise(self, image: np.ndarray, *, hint: Optional[str] = None, scenario: str = "AUTO",
                  side: str = "FRONT") -> OcrOutput: ...


def sort_reading_order(lines: list[OcrLine]) -> list[OcrLine]:
    """Top-to-bottom, then left-to-right for boxes on the same visual row."""
    rows: list[list[OcrLine]] = []
    for ln in sorted(lines, key=lambda l: l.cy):
        if rows and abs(rows[-1][0].cy - ln.cy) < 0.5 * max(ln.height, rows[-1][0].height):
            rows[-1].append(ln)
        else:
            rows.append([ln])
    return [ln for row in rows for ln in sorted(row, key=lambda l: l.x0)]


# RapidOCR
RAPIDOCR_MODELS = {
    "Det": "PP-OCRv6_det_small.onnx",
    "Rec": "PP-OCRv6_rec_small.onnx",
    "Cls": "ch_ppocr_mobile_v2.0_cls_mobile.onnx",
}


def rapidocr_model_dir() -> Path:
    import rapidocr  # local import: the mock path must work without the package

    return Path(rapidocr.__file__).resolve().parent / "models"


def check_rapidocr_models() -> dict[str, bool]:
    d = rapidocr_model_dir()
    return {f: (d / f).is_file() for f in RAPIDOCR_MODELS.values()}


class RapidOcrEngine:
    name = "rapidocr"
    is_mock = False
    model = "PP-OCRv6 det/rec small + PP-OCR mobile cls (ONNX)"

    def __init__(self, threads: int = 4, pool_size: int = 2, det_limit_side: int = 960):
        self.threads, self.pool_size, self.det_limit_side = threads, pool_size, det_limit_side
        try:
            self.version = metadata.version("rapidocr")
        except metadata.PackageNotFoundError:
            self.version = "not-installed"
        self._pool: "queue.Queue" = queue.Queue()
        self._ready = threading.Event()
        self.error: Optional[str] = None

    @property
    def ready(self) -> bool:
        return self._ready.is_set()

    def _params(self) -> dict:
        d = rapidocr_model_dir()
        return {
            # Explicit model paths: RapidOCR only downloads when no model_path is configured.
            "Det.model_path": str(d / RAPIDOCR_MODELS["Det"]),
            "Rec.model_path": str(d / RAPIDOCR_MODELS["Rec"]),
            "Cls.model_path": str(d / RAPIDOCR_MODELS["Cls"]),
            "Global.use_cls": True,
            "Global.log_level": "error",
            "Det.limit_type": "max",
            "Det.limit_side_len": self.det_limit_side,
            "EngineConfig.onnxruntime.intra_op_num_threads": self.threads,
            "EngineConfig.onnxruntime.inter_op_num_threads": 1,
        }

    def initialise(self) -> None:
        """Load models (one instance per concurrent slot) and warm up. Never downloads anything."""
        try:
            missing = [f for f, ok in check_rapidocr_models().items() if not ok]
            if missing:
                raise EngineNotReady(f"OCR model files missing: {', '.join(missing)}. Run the setup step.")
            from rapidocr import RapidOCR

            for _ in range(self.pool_size):
                eng = RapidOCR(params=self._params())
                eng(np.full((120, 400, 3), 255, dtype=np.uint8))  # warm-up
                self._pool.put(eng)
            self._ready.set()
            log.info("ocr engine ready", extra={"processing_module": "ocr", "status": "READY"})
        except Exception as exc:  # recorded for /health; the service keeps running for the other modules
            self.error = str(exc) if isinstance(exc, EngineNotReady) else f"{type(exc).__name__}: engine failed to initialise"
            log.error("ocr engine failed to initialise", extra={"processing_module": "ocr", "status": "FAILED"})

    def recognise(self, image: np.ndarray, *, hint: Optional[str] = None, scenario: str = "AUTO",
                  side: str = "FRONT") -> OcrOutput:
        if not self.ready:
            raise EngineNotReady(self.error or "OCR engine is not ready")
        started = time.perf_counter()
        eng = self._pool.get()
        try:
            out = eng(image)
        finally:
            self._pool.put(eng)
        lines: list[OcrLine] = []
        if out.txts:
            for txt, score, box in zip(out.txts, out.scores, out.boxes):
                pts = np.asarray(box)
                lines.append(OcrLine(str(txt), float(score), float(pts[:, 0].min()), float(pts[:, 1].min()),
                                     float(pts[:, 0].max()), float(pts[:, 1].max())))
        el = list(out.elapse_list or [])
        detail = {k: int((v or 0) * 1000) for k, v in zip(("det", "cls", "rec"), el + [None] * (3 - len(el)))}
        return OcrOutput(sort_reading_order(lines), int((time.perf_counter() - started) * 1000), detail)


# mock
class MockOcrEngine:
    """Returns synthetic lines for the hinted document type. It does not read the image."""

    name = "mock"
    version = "mock-2"
    model = "none (synthetic text)"
    is_mock = True
    error: Optional[str] = None

    def __init__(self, lines_override: Optional[list[OcrLine]] = None):
        self.lines_override = lines_override

    @property
    def ready(self) -> bool:
        return True

    def initialise(self) -> None:
        pass

    def recognise(self, image: np.ndarray, *, hint: Optional[str] = None, scenario: str = "AUTO",
                  side: str = "FRONT") -> OcrOutput:
        from modules.ocr.synthetic import document_lines

        if self.lines_override is not None:
            return OcrOutput(list(self.lines_override), 1)
        if scenario == "FAILURE":
            return OcrOutput([], 1)
        score = 0.72 if scenario == "LOW_CONFIDENCE" else 0.97
        texts = document_lines(hint or "PAN", side=side)
        lines = [OcrLine(t, score, 40, 40 + i * 50, 40 + 18 * len(t), 80 + i * 50) for i, t in enumerate(texts)]
        return OcrOutput(lines, 1)
