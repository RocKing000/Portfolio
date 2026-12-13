"""The frame decoder behind liveness, selfie and face match has the same limits as the document decoder."""
import io

import pytest
from PIL import Image

from app.common import imaging
from app.common.imaging import InvalidImageError
from modules.liveness import engine


def _encoded(fmt: str, size=(96, 96)) -> bytes:
    buf = io.BytesIO()
    Image.new("RGB", size, (120, 120, 120)).save(buf, format=fmt)
    return buf.getvalue()


def test_jpeg_and_png_are_read():
    assert engine.decode_frame(_encoded("JPEG")).size == engine.decode_frame(_encoded("PNG")).size == (96, 96)


@pytest.mark.parametrize("fmt", ["GIF", "BMP", "TIFF"])
def test_other_formats_are_refused(fmt):
    with pytest.raises(InvalidImageError):
        engine.decode_frame(_encoded(fmt))


def test_an_oversized_frame_is_refused_before_decoding(monkeypatch):
    monkeypatch.setattr(engine, "MAX_PIXELS", 1000)
    with pytest.raises(InvalidImageError, match="too many pixels"):
        engine.decode_frame(_encoded("PNG"))
    assert imaging.MAX_PIXELS > 1000
