"""Fictitious, procedurally drawn faces for plumbing tests. They are NOT real people and NOT biometric samples.

They exercise the detector/pose/quality code paths only. They say nothing about detection accuracy on real faces and
nothing about presentation-attack detection.
"""
from __future__ import annotations

import io

from PIL import Image, ImageDraw, ImageFilter


def draw_face(width: int = 640, height: int = 480, *, yaw: float = 0.0, cx: float = 0.5, cy: float = 0.5,
              scale: float = 1.0, brightness: int = 0, glare: bool = False, bg: int = 200, eyes_closed: bool = False) -> Image.Image:
    """A cartoon head. ``yaw`` in [-1, 1] shifts the features sideways inside the head outline (crude head turn)."""
    img = Image.new("RGB", (width, height), (bg, bg, bg))
    d = ImageDraw.Draw(img)
    fw, fh = int(height * 0.50 * scale), int(height * 0.66 * scale)
    x0, y0 = int(width * cx - fw / 2), int(height * cy - fh / 2)
    skin = tuple(max(0, min(255, c + brightness)) for c in (224, 172, 140))
    d.ellipse([x0, y0, x0 + fw, y0 + fh], fill=skin, outline=(90, 60, 40), width=3)
    d.pieslice([x0 - 4, y0 - 6, x0 + fw + 4, y0 + int(fh * 0.55)], 180, 360, fill=(50, 35, 25))  # hair
    shift = yaw * fw * 0.22
    mid = x0 + fw / 2 + shift
    ey = y0 + fh * 0.42
    for sx in (-1, 1):
        ex = mid + sx * fw * 0.20
        if eyes_closed:  # a lid line instead of sclera and iris
            d.line([ex - fw * 0.075, ey, ex + fw * 0.075, ey], fill=(60, 40, 30), width=3)
        else:
            d.ellipse([ex - fw * 0.075, ey - fh * 0.035, ex + fw * 0.075, ey + fh * 0.035], fill=(250, 250, 250), outline=(60, 40, 30))
            d.ellipse([ex - fw * 0.03, ey - fh * 0.03, ex + fw * 0.03, ey + fh * 0.03], fill=(40, 25, 15))
        d.line([ex - fw * 0.09, ey - fh * 0.08, ex + fw * 0.09, ey - fh * 0.085], fill=(50, 35, 25), width=4)
    d.polygon([(mid, ey), (mid - fw * 0.06 + shift * 0.3, ey + fh * 0.22), (mid + fw * 0.06 + shift * 0.3, ey + fh * 0.22)], fill=(200, 140, 110), outline=(120, 80, 60))
    d.ellipse([mid - fw * 0.13, y0 + fh * 0.72, mid + fw * 0.13, y0 + fh * 0.80], fill=(170, 70, 70), outline=(100, 40, 40))
    img = img.filter(ImageFilter.GaussianBlur(1.2))
    if glare:
        g = ImageDraw.Draw(img)
        g.ellipse([x0 + fw * 0.1, y0 + fh * 0.05, x0 + fw * 0.9, y0 + fh * 0.6], fill=(255, 255, 255))
    return img


def face_jpeg(**kw) -> bytes:
    buf = io.BytesIO()
    draw_face(**kw).save(buf, format="JPEG", quality=92)
    return buf.getvalue()
