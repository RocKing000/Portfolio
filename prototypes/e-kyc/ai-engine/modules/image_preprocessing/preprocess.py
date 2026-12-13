"""Image validation and preprocessing for OCR.

Everything happens in memory: no temporary files are written and no image content is logged.
Steps (each recorded in ``PreprocessResult.steps``):
  1. validate  - magic bytes, byte size, pixel dimensions (decompression-bomb guard) before decoding
  2. orient    - apply the EXIF orientation tag
  3. quality   - brightness, contrast, sharpness (variance of Laplacian), resolution
  4. boundary  - find the card outline and correct perspective (falls back to the full frame)
  5. resize    - scale so the long side is within [min_long_side, max_long_side]
  6. enhance   - CLAHE local contrast on the luminance channel when contrast is low
The recogniser works best on natural colour/grey images, so global binarisation is not applied by default;
``binarise`` is available for engines that need it.
"""
from __future__ import annotations

import io
import time
from dataclasses import dataclass, field

import cv2
import numpy as np
from PIL import Image, ImageOps, UnidentifiedImageError

MAX_PIXELS = 40_000_000  # refuse anything larger before decoding (decompression bomb guard)
MIN_SIDE = 64


class ImageRejected(ValueError):
    """The image cannot be processed. ``code`` is machine-readable and contains no image data."""

    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


@dataclass
class Quality:
    width: int
    height: int
    brightness: float
    contrast: float
    sharpness: float
    issues: list[str] = field(default_factory=list)


@dataclass
class PreprocessResult:
    image: np.ndarray  # BGR uint8, ready for OCR
    quality: Quality
    boundary_found: bool
    steps: list[str]
    duration_ms: int


@dataclass(frozen=True)
class PreprocessOptions:
    max_bytes: int = 6 * 1024 * 1024
    min_long_side: int = 1000
    max_long_side: int = 1600
    min_brightness: float = 35.0
    max_brightness: float = 245.0
    min_contrast: float = 18.0
    min_sharpness: float = 25.0
    max_glare_fraction: float = 0.05  # share of saturated pixels on the card; heuristic, calibrate on real photos
    detect_boundary: bool = True


def decode(raw: bytes, opts: PreprocessOptions) -> np.ndarray:
    if len(raw) > opts.max_bytes:
        raise ImageRejected("IMAGE_TOO_LARGE", f"Image exceeds {opts.max_bytes} bytes")
    if not (raw[:3] == b"\xff\xd8\xff" or raw[:8] == b"\x89PNG\r\n\x1a\n"):
        raise ImageRejected("UNSUPPORTED_FORMAT", "Only JPEG and PNG images are accepted")
    try:
        img = Image.open(io.BytesIO(raw))
        w, h = img.size  # header only; pixels not decoded yet
        if w * h > MAX_PIXELS:
            raise ImageRejected("IMAGE_DIMENSIONS_TOO_LARGE", "Image has too many pixels")
        if w < MIN_SIDE or h < MIN_SIDE:
            raise ImageRejected("IMAGE_TOO_SMALL", f"Image is too small (minimum {MIN_SIDE}x{MIN_SIDE})")
        img.load()
        img = ImageOps.exif_transpose(img)
        rgb = np.asarray(img.convert("RGB"))
    except ImageRejected:
        raise
    except (UnidentifiedImageError, OSError, SyntaxError, ValueError, Image.DecompressionBombError) as exc:
        raise ImageRejected("IMAGE_UNREADABLE", "Image could not be decoded") from exc
    return cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)


def assess(bgr: np.ndarray, opts: PreprocessOptions) -> Quality:
    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    small = _fit(gray, 640)
    brightness = float(small.mean())
    contrast = float(small.std())
    sharpness = float(cv2.Laplacian(small, cv2.CV_64F).var())
    issues: list[str] = []
    if brightness < opts.min_brightness:
        issues.append("TOO_DARK")
    if brightness > opts.max_brightness:
        issues.append("OVEREXPOSED")
    if contrast < opts.min_contrast:
        issues.append("LOW_CONTRAST")
    if sharpness < opts.min_sharpness:
        issues.append("BLURRY")
    h, w = gray.shape
    if max(w, h) < 640 or min(w, h) < 360:
        issues.append("LOW_RESOLUTION")
    return Quality(w, h, round(brightness, 1), round(contrast, 1), round(sharpness, 1), issues)


def _fit(img: np.ndarray, long_side: int) -> np.ndarray:
    h, w = img.shape[:2]
    scale = long_side / max(h, w)
    if scale >= 1:
        return img
    return cv2.resize(img, (int(w * scale), int(h * scale)), interpolation=cv2.INTER_AREA)


def _order(pts: np.ndarray) -> np.ndarray:
    s, d = pts.sum(axis=1), np.diff(pts, axis=1).ravel()
    return np.array([pts[np.argmin(s)], pts[np.argmin(d)], pts[np.argmax(s)], pts[np.argmax(d)]], dtype=np.float32)


def find_document_quad(bgr: np.ndarray) -> np.ndarray | None:
    """Largest convex 4-sided contour covering 20-98% of the frame, in full-resolution coordinates."""
    h, w = bgr.shape[:2]
    scale = 800 / max(h, w) if max(h, w) > 800 else 1.0
    small = cv2.resize(bgr, (int(w * scale), int(h * scale))) if scale != 1.0 else bgr
    gray = cv2.GaussianBlur(cv2.cvtColor(small, cv2.COLOR_BGR2GRAY), (5, 5), 0)
    edges = cv2.dilate(cv2.Canny(gray, 50, 150), np.ones((3, 3), np.uint8), iterations=1)
    contours, _ = cv2.findContours(edges, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    area = small.shape[0] * small.shape[1]
    for c in sorted(contours, key=cv2.contourArea, reverse=True)[:5]:
        approx = cv2.approxPolyDP(c, 0.02 * cv2.arcLength(c, True), True)
        if len(approx) == 4 and cv2.isContourConvex(approx) and 0.20 * area < cv2.contourArea(approx) < 0.98 * area:
            return _order(approx.reshape(4, 2).astype(np.float32) / scale)
    return None


def warp(bgr: np.ndarray, quad: np.ndarray) -> np.ndarray:
    tl, tr, br, bl = quad
    width = int(max(np.linalg.norm(br - bl), np.linalg.norm(tr - tl)))
    height = int(max(np.linalg.norm(tr - br), np.linalg.norm(tl - bl)))
    dst = np.array([[0, 0], [width - 1, 0], [width - 1, height - 1], [0, height - 1]], dtype=np.float32)
    return cv2.warpPerspective(bgr, cv2.getPerspectiveTransform(quad, dst), (width, height))


def glare_fraction(bgr: np.ndarray) -> float:
    """Share of pixels washed out by specular glare: saturated in every channel *and* brighter than the paper.

    A white page (e-Aadhaar, e-PAN, a white letter) is saturated everywhere and is not glare, so saturation is measured
    against the card's own paper level (30th percentile of brightness). Limitation: on a card whose paper is itself saturated a
    glare spot cannot be told apart from the page, so it is not detected there (see KNOWN_LIMITATIONS)."""
    small = _fit(bgr, 640)
    sat = small.min(axis=2) >= 250
    gray = cv2.cvtColor(small, cv2.COLOR_BGR2GRAY)
    paper = float(np.percentile(gray, 30))  # robust to a glare spot covering part of the card
    if paper >= 250:  # white document: saturation is the paper, not glare (paper this bright cannot be told from glare)
        return 0.0
    return float((sat & (gray >= paper + 8)).mean())


def resize_for_ocr(bgr: np.ndarray, opts: PreprocessOptions) -> tuple[np.ndarray, str | None]:
    h, w = bgr.shape[:2]
    long_side = max(h, w)
    if long_side > opts.max_long_side:
        s = opts.max_long_side / long_side
        return cv2.resize(bgr, (int(w * s), int(h * s)), interpolation=cv2.INTER_AREA), "downscale"
    if long_side < opts.min_long_side:
        s = min(opts.min_long_side / long_side, 3.0)
        return cv2.resize(bgr, (int(w * s), int(h * s)), interpolation=cv2.INTER_CUBIC), "upscale"
    return bgr, None


def clahe(bgr: np.ndarray) -> np.ndarray:
    lab = cv2.cvtColor(bgr, cv2.COLOR_BGR2LAB)
    l, a, b = cv2.split(lab)
    l = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(8, 8)).apply(l)
    return cv2.cvtColor(cv2.merge((l, a, b)), cv2.COLOR_LAB2BGR)


def denoise(bgr: np.ndarray) -> np.ndarray:
    return cv2.bilateralFilter(bgr, 5, 40, 40)


def binarise(bgr: np.ndarray) -> np.ndarray:
    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    th = cv2.adaptiveThreshold(gray, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY, 31, 10)
    return cv2.cvtColor(th, cv2.COLOR_GRAY2BGR)


def rotate(bgr: np.ndarray, degrees: int) -> np.ndarray:
    codes = {90: cv2.ROTATE_90_CLOCKWISE, 180: cv2.ROTATE_180, 270: cv2.ROTATE_90_COUNTERCLOCKWISE}
    return cv2.rotate(bgr, codes[degrees]) if degrees in codes else bgr


def preprocess(raw: bytes, opts: PreprocessOptions = PreprocessOptions()) -> PreprocessResult:
    started = time.perf_counter()
    steps = ["validate", "exif_orientation"]
    bgr = decode(raw, opts)
    quality = assess(bgr, opts)
    steps.append("quality")
    if "TOO_DARK" in quality.issues and quality.brightness < 15:
        raise ImageRejected("IMAGE_TOO_DARK", "Image is too dark to read")

    boundary = False
    if opts.detect_boundary:
        quad = find_document_quad(bgr)
        if quad is not None:
            warped = warp(bgr, quad)
            if min(warped.shape[:2]) >= MIN_SIDE:
                bgr, boundary = warped, True
                steps.append("perspective_correction")
    glare = glare_fraction(bgr)
    if glare > opts.max_glare_fraction:
        quality.issues.append("GLARE")
    bgr, resized = resize_for_ocr(bgr, opts)
    if resized:
        steps.append(resized)
    if "LOW_CONTRAST" in quality.issues or "TOO_DARK" in quality.issues or "OVEREXPOSED" in quality.issues:
        bgr = clahe(bgr)
        steps.append("clahe")
    # Denoising is not applied by default: on measured synthetic noise it did not improve recognition and it
    # costs time. ``denoise`` stays available for engines or inputs that need it.
    return PreprocessResult(bgr, quality, boundary, steps, int((time.perf_counter() - started) * 1000))
