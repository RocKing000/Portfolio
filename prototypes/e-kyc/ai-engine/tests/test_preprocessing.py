"""Image validation and preprocessing (no OCR engine needed)."""
from __future__ import annotations

import io
import os
import tempfile

import numpy as np
import pytest
from PIL import Image

from modules.image_preprocessing.preprocess import (
    ImageRejected,
    PreprocessOptions,
    decode,
    find_document_quad,
    glare_fraction,
    preprocess,
)
from tests.fixtures.synthetic_cards import card_bytes, card_image


def _bytes(img: Image.Image, fmt="PNG", **kw) -> bytes:
    buf = io.BytesIO()
    img.save(buf, fmt, **kw)
    return buf.getvalue()


@pytest.mark.parametrize("raw,code", [
    (b"GIF89a" + b"\0" * 100, "UNSUPPORTED_FORMAT"),
    (b"\xff\xd8\xff" + b"not really a jpeg" * 10, "IMAGE_UNREADABLE"),
])
def test_rejects_non_images(raw, code):
    with pytest.raises(ImageRejected) as e:
        decode(raw, PreprocessOptions())
    assert e.value.code == code


def test_rejects_oversized_bytes_small_and_huge_dimensions():
    with pytest.raises(ImageRejected) as e:
        decode(b"\x89PNG\r\n\x1a\n" + b"0" * 2000, PreprocessOptions(max_bytes=1000))
    assert e.value.code == "IMAGE_TOO_LARGE"
    with pytest.raises(ImageRejected) as e:
        decode(_bytes(Image.new("RGB", (40, 40))), PreprocessOptions())
    assert e.value.code == "IMAGE_TOO_SMALL"
    # 8000 x 6000 = 48 MP of a single colour: a few KB on disk, refused before pixels are decoded
    with pytest.raises(ImageRejected) as e:
        decode(_bytes(Image.new("L", (8000, 6000))), PreprocessOptions())
    assert e.value.code == "IMAGE_DIMENSIONS_TOO_LARGE"


def test_exif_orientation_is_applied():
    img = Image.new("RGB", (400, 200), (255, 255, 255))
    exif = Image.Exif()
    exif[0x0112] = 6  # rotate 90 CW on display
    bgr = decode(_bytes(img, "JPEG", exif=exif), PreprocessOptions())
    assert bgr.shape[:2] == (400, 200)


def test_card_boundary_is_found_and_perspective_corrected():
    r = preprocess(card_bytes("PAN", variant="perspective"))
    assert r.boundary_found and "perspective_correction" in r.steps
    h, w = r.image.shape[:2]
    assert 1.4 < w / h < 1.8  # ID-1 card aspect is about 1.586


def test_no_boundary_on_featureless_image_falls_back_to_full_frame():
    bgr = np.full((500, 800, 3), 180, np.uint8)
    assert find_document_quad(bgr) is None


def test_quality_issues_are_reported():
    assert "BLURRY" in preprocess(card_bytes("PAN", variant="blur")).quality.issues
    assert "LOW_RESOLUTION" in preprocess(card_bytes("PAN", variant="lowres")).quality.issues
    assert "GLARE" in preprocess(card_bytes("PAN", variant="glare")).quality.issues
    clean = preprocess(card_bytes("PAN"))
    assert clean.quality.issues == []


def test_glare_metric_separates_clean_from_glare():
    clean = np.asarray(card_image("VOTER_ID"))[..., ::-1]
    glare = np.asarray(card_image("VOTER_ID", variant="glare"))[..., ::-1]
    assert glare_fraction(clean) < 0.05 < glare_fraction(glare)


def test_very_dark_image_is_rejected():
    with pytest.raises(ImageRejected) as e:
        preprocess(_bytes(Image.new("RGB", (800, 500), (5, 5, 5))))
    assert e.value.code == "IMAGE_TOO_DARK"


def test_low_resolution_is_upscaled_for_ocr():
    r = preprocess(card_bytes("PAN", variant="lowres"))
    # the card crop (~250 px wide) is enlarged, capped at 3x so artefacts are not magnified further
    assert "upscale" in r.steps and 700 <= max(r.image.shape[:2]) <= 1000


def test_preprocessing_writes_no_temporary_files():
    tmp = tempfile.gettempdir()
    before = set(os.listdir(tmp))
    for v in ("clean", "perspective", "dark", "lowres"):
        preprocess(card_bytes("AADHAAR", variant=v))
    assert set(os.listdir(tmp)) - before == set()
