"""Fictitious passport data pages with a cartoon portrait. NOT a real document layout and NOT a biometric sample."""
from __future__ import annotations

import io

from PIL import Image, ImageDraw, ImageFilter

from tests.fixtures.synthetic_faces import draw_face

PW, PH = 1250, 880


def passport_page(*, with_portrait: bool = True, two_portraits: bool = False, ghost: bool = True, portrait_scale: float = 1.0,
                  blur: float = 0.0, brightness: int = 0, glare: bool = False, on_table: bool = True, rotate: int = 0) -> Image.Image:
    page = Image.new("RGB", (PW, PH), (236, 232, 218))
    d = ImageDraw.Draw(page)
    d.rectangle([0, 0, PW - 1, 60], fill=(60, 80, 140))
    for i, y in enumerate((120, 200, 280, 360, 440)):
        d.rectangle([520, y, 1150, y + 22], fill=(120, 120, 120))
    d.rectangle([40, PH - 150, PW - 40, PH - 60], fill=(250, 250, 250), outline=(80, 80, 80))
    d.text((60, PH - 130), "P<XXXSYNTHETIC<<SAMPLE<<<<<<<<<<<<<<<<<<<<<<<<<<<<", fill=(0, 0, 0))
    if with_portrait:
        side = int(400 * portrait_scale)
        face = draw_face(side, side, brightness=brightness, glare=glare)
        page.paste(face, (60 + (400 - side) // 2, 150 + (400 - side) // 2))
        if two_portraits:
            page.paste(draw_face(side, side), (60, 150 + side + 10 if side < 300 else 150))
    if ghost and with_portrait:
        page.paste(draw_face(170, 170), (900, 560))
    if blur:
        page = page.filter(ImageFilter.GaussianBlur(blur))
    if on_table:
        canvas = Image.new("RGB", (PW + 240, PH + 240), (35, 40, 48))
        canvas.paste(page, (120, 120))
        page = canvas
    if rotate:
        page = page.rotate(rotate, expand=True)
    return page


def passport_jpeg(**kw) -> bytes:
    buf = io.BytesIO()
    passport_page(**kw).save(buf, format="JPEG", quality=92)
    return buf.getvalue()
