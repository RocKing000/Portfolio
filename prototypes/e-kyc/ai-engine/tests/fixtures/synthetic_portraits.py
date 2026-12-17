"""Fictitious Aadhaar, PAN and passport pictures carrying a cartoon portrait, for portrait-location tests.

The layouts are the simplified ones of ``synthetic_cards``; the portrait is the drawn head of ``synthetic_faces``. Nothing here
is a real person, a real card or a biometric sample, and nothing about it says how the locator behaves on real documents.
"""
from __future__ import annotations

import io

from PIL import Image

from tests.fixtures.synthetic_cards import CANVAS_H, CANVAS_W, CARD_H, CARD_W, render_card
from tests.fixtures.synthetic_faces import draw_face

# x, y, width, height on the 1000 x 630 card: where each layout keeps its photograph, clear of the printed text.
PHOTO = {"AADHAAR": (50, 170, 221, 265), "PAN": (700, 210, 221, 265), "PASSPORT": (60, 170, 221, 265)}


def card_with_portraits(doc_type: str, boxes: list[tuple[int, int, int, int]] | None = None, *, rotate: int = 0) -> Image.Image:
    """The card on a table. ``boxes``: portraits to paste; None means the usual one, an empty list means no photograph."""
    card = render_card(doc_type)
    for x, y, w, h in (boxes if boxes is not None else [PHOTO[doc_type]]):
        card.paste(draw_face(w, h), (x, y))
    canvas = Image.new("RGB", (CANVAS_W, CANVAS_H), (96, 90, 84))
    canvas.paste(card, ((CANVAS_W - CARD_W) // 2, (CANVAS_H - CARD_H) // 2))
    return canvas.rotate(-rotate, expand=True) if rotate else canvas


def card_jpeg(doc_type: str, boxes: list[tuple[int, int, int, int]] | None = None, *, rotate: int = 0, quality: int = 92) -> bytes:
    out = io.BytesIO()
    card_with_portraits(doc_type, boxes, rotate=rotate).save(out, "JPEG", quality=quality)
    return out.getvalue()
