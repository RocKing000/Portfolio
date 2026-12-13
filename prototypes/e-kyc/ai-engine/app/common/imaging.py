"""Image helpers shared by the mock providers.

Only lightweight, non-ML image statistics are computed here (decode, size,
mean brightness, contrast). Nothing is persisted and no image content is logged.
"""
from __future__ import annotations

import base64
import binascii
import hashlib
import io
import random
from dataclasses import dataclass

from PIL import Image, ImageStat, UnidentifiedImageError

from app.core.config import settings
from app.schemas.contracts import ImagePayload, ImageQuality
from modules.image_preprocessing.preprocess import MAX_PIXELS


class InvalidImageError(ValueError):
    """Raised when an image payload cannot be decoded or is not allowed."""


@dataclass(frozen=True)
class DecodedImage:
    raw: bytes
    image: Image.Image
    digest: str

    def rng(self, salt: str = "") -> random.Random:
        """Deterministic RNG seeded from the image hash: same image -> same mock output."""
        return random.Random(int(hashlib.sha256((self.digest + salt).encode()).hexdigest()[:16], 16))


def decode_image(payload: ImagePayload) -> DecodedImage:
    try:
        raw = base64.b64decode(payload.content_base64, validate=True)
    except (binascii.Error, ValueError) as exc:
        raise InvalidImageError("Image is not valid base64") from exc

    if len(raw) > settings.max_image_bytes:
        raise InvalidImageError(f"Image exceeds {settings.max_image_bytes} bytes")

    is_jpeg = raw[:3] == b"\xff\xd8\xff"
    is_png = raw[:8] == b"\x89PNG\r\n\x1a\n"
    if not (is_jpeg or is_png):
        raise InvalidImageError("Only JPEG and PNG images are accepted")

    try:
        image = Image.open(io.BytesIO(raw))  # header only; pixels not decoded yet
        if image.width * image.height > MAX_PIXELS:
            raise InvalidImageError("Image has too many pixels")
        image.load()
    except InvalidImageError:
        raise
    except (UnidentifiedImageError, OSError, SyntaxError, ValueError, Image.DecompressionBombError) as exc:
        raise InvalidImageError("Image could not be decoded") from exc

    if image.width < 64 or image.height < 64:
        raise InvalidImageError("Image is too small (minimum 64x64)")

    return DecodedImage(raw=raw, image=image, digest=hashlib.sha256(raw).hexdigest())


def assess_quality(img: DecodedImage) -> ImageQuality:
    gray = img.image.convert("L")
    gray.thumbnail((320, 320))
    stat = ImageStat.Stat(gray)
    brightness = round(stat.mean[0], 2)
    contrast = round(stat.stddev[0], 2)

    issues: list[str] = []
    if brightness < settings.min_brightness:
        issues.append("TOO_DARK")
    if brightness > settings.max_brightness:
        issues.append("OVEREXPOSED")
    if contrast < settings.min_contrast:
        issues.append("LOW_CONTRAST")
    if img.image.width < 320 or img.image.height < 240:
        issues.append("LOW_RESOLUTION")

    return ImageQuality(
        width=img.image.width,
        height=img.image.height,
        brightness=brightness,
        contrast=contrast,
        is_acceptable=not issues,
        issues=issues,
    )


# Bump when the logic of assess_quality changes. The .NET shadow comparison records it with every result and
# reports NOT_COMPARABLE rather than MISMATCH when the baseline and the shadow ran different versions.
QUALITY_IMPLEMENTATION_VERSION = "quality-v1"


def quality_config_version() -> str:
    """Identifies the thresholds assess_quality applies (not the image), e.g. b35-245-c10-r320x240."""
    return f"b{settings.min_brightness:g}-{settings.max_brightness:g}-c{settings.min_contrast:g}-r320x240"
