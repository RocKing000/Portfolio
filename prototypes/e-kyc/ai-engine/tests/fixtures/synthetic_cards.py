"""Renders synthetic identity-card images for OCR tests.

All content is fictitious (see modules/ocr/synthetic.py). Layouts are simplified approximations of the five
card types: they carry the same labels and value formats, not the issuers' artwork, emblems or security
features. Images are generated in memory; nothing is written unless a caller saves them.

    python -m tests.fixtures.synthetic_cards OUTPUT_DIR   # writes every variant as JPEG (for manual/e2e use)
"""
from __future__ import annotations

import io
import sys
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

from modules.ocr.synthetic import (MRZ_LINES, TEST_AADHAAR, TEST_DL, TEST_EPIC, TEST_FILE_NUMBER, TEST_OLD_PASSPORT,
                                   TEST_PAN, TEST_PASSPORT, TEST_VID)

CARD_W, CARD_H = 1000, 630
CANVAS_W, CANVAS_H = 1280, 860
VARIANTS = ("clean", "blur", "dark", "glare", "rotated", "perspective", "lowres", "noise", "jpeg")

Item = tuple[str, int, int, int]  # text, x, y, font size


@lru_cache(maxsize=None)
def _font(size: int, mono: bool = False) -> ImageFont.ImageFont:
    candidates = ["consola.ttf", "DejaVuSansMono.ttf"] if mono else ["arial.ttf", "DejaVuSans.ttf"]
    for name in candidates:
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            continue
    return ImageFont.load_default(size=size)


def _aadhaar_number(masked: bool) -> str:
    a = TEST_AADHAAR
    return f"XXXX XXXX {a[-4:]}" if masked else f"{a[:4]} {a[4:8]} {a[8:]}"


def layout(doc_type: str, side: str = "FRONT", *, aadhaar_masked: bool = True, with_vid: bool = False,
           expired: bool = False, dl_valid_till: str = "14/03/2039") -> tuple[tuple[int, int, int], list[Item], list[tuple[str, int, int, int]]]:
    """(card colour, text items, mono text items) for a document side."""
    mono: list[tuple[str, int, int, int]] = []
    if doc_type == "AADHAAR":
        if side == "BACK":
            items = [("Unique Identification Authority of India", 200, 40, 30), ("Address:", 60, 150, 28),
                     ("S/O SAMPLE PARENT, 12 DEMO STREET,", 60, 195, 28),
                     ("SAMPLE NAGAR, TESTCITY, MAHARASHTRA 400001", 60, 240, 28),
                     (_aadhaar_number(aadhaar_masked), 330, 520, 44)]
            return (245, 245, 240), items, mono
        items = [("GOVERNMENT OF INDIA", 330, 40, 36), ("SAMPLE PERSON", 330, 190, 32), ("DOB: 14/08/1990", 330, 245, 30),
                 ("FEMALE", 330, 300, 30), (_aadhaar_number(aadhaar_masked), 300, 470, 46),
                 ("Mera Aadhaar, Meri Pehchan", 330, 560, 26)]
        if with_vid:
            items.append((f"VID : {TEST_VID}", 300, 530, 24))
        return (250, 250, 245), items, mono
    if doc_type == "PAN":
        items = [("INCOME TAX DEPARTMENT", 60, 40, 34), ("GOVT. OF INDIA", 640, 40, 30),
                 ("Permanent Account Number Card", 60, 120, 28), (TEST_PAN, 60, 165, 40), ("Name", 60, 250, 24),
                 ("SAMPLE PERSON", 60, 285, 32), ("Father's Name", 60, 345, 24), ("SAMPLE PARENT", 60, 380, 32),
                 ("Date of Birth", 60, 440, 24), ("14/08/1990", 60, 475, 32)]
        return (225, 235, 245), items, mono
    if doc_type == "PASSPORT" and side == "BACK":
        items = [("Name of Father / Legal Guardian", 60, 40, 22), ("SAMPLE PARENT", 60, 70, 28),
                 ("Name of Mother", 60, 120, 22), ("SAMPLE MOTHER", 60, 150, 28),
                 ("Name of Spouse", 60, 200, 22), ("SAMPLE SPOUSE", 60, 230, 28),
                 ("Address", 60, 290, 22), ("12 DEMO STREET, SAMPLE NAGAR,", 60, 320, 28),
                 ("TESTCITY, MAHARASHTRA 400001", 60, 360, 28),
                 ("Old Passport No.", 60, 430, 22), (TEST_OLD_PASSPORT, 60, 460, 28),
                 ("File No.", 60, 520, 22), (TEST_FILE_NUMBER, 60, 550, 28)]
        return (240, 238, 230), items, mono
    if doc_type == "PASSPORT":
        expiry = "31/07/2020" if expired else "31/07/2034"
        items = [("REPUBLIC OF INDIA", 330, 20, 34), ("Type", 330, 75, 20), ("P", 330, 100, 28),
                 ("Country Code", 450, 75, 20), ("IND", 450, 100, 28), ("Passport No.", 700, 75, 20),
                 (TEST_PASSPORT, 700, 100, 30), ("Surname", 330, 150, 20), ("DEMO", 330, 175, 28),
                 ("Given Name(s)", 330, 220, 20), ("SAMPLE PERSON", 330, 245, 28), ("Nationality", 330, 290, 20),
                 ("INDIAN", 330, 315, 28), ("Sex", 520, 290, 20), ("F", 520, 315, 28), ("Date of Birth", 640, 290, 20),
                 ("14/08/1990", 640, 315, 28), ("Place of Birth", 330, 360, 20), ("TESTCITY, MAHARASHTRA", 330, 385, 28),
                 ("Place of Issue", 330, 425, 20), ("MUMBAI", 330, 450, 28), ("Date of Issue", 600, 425, 20),
                 ("01/08/2024", 600, 450, 28), ("Date of Expiry", 800, 425, 20), (expiry, 800, 450, 28)]
        l1, l2 = MRZ_LINES
        if expired:
            from tests.fixtures.mrz import td3  # expired variant needs matching MRZ check digits
            l1, l2 = td3("DEMO", "SAMPLE PERSON", TEST_PASSPORT, "900814", "F", "200731")
        mono = [(l1, 30, 520, 34), (l2, 30, 570, 34)]
        return (240, 238, 230), items, mono
    if doc_type == "DRIVING_LICENSE":
        if side == "BACK":
            items = [("Address:", 60, 60, 28), ("12 DEMO STREET, SAMPLE NAGAR,", 60, 105, 28), ("TESTCITY 411001", 60, 150, 28),
                     ("COV: LMV MCWG", 60, 260, 30), ("Issuing Authority: RTO TESTCITY", 60, 330, 28)]
            return (235, 240, 250), items, mono
        items = [("Union of India", 330, 30, 30), ("Maharashtra State Motor Driving Licence", 200, 75, 30),
                 (f"DL No: {TEST_DL[:4]} {TEST_DL[4:]}", 330, 150, 32), ("DOI: 15/03/2019", 330, 210, 28),
                 (f"Valid Till: {dl_valid_till} (NT)", 330, 260, 28), ("Name: SAMPLE PERSON", 330, 330, 30),
                 ("S/D/W of: SAMPLE PARENT", 330, 385, 28), ("DOB: 14/08/1990", 330, 440, 28)]
        return (235, 240, 250), items, mono
    if doc_type == "VOTER_ID":
        if side == "BACK":
            items = [("Address:", 60, 60, 28), ("12 DEMO STREET, SAMPLE NAGAR,", 60, 105, 28), ("TESTCITY 400001", 60, 150, 28),
                     ("Electoral Registration Officer", 60, 400, 26)]
            return (245, 245, 250), items, mono
        items = [("ELECTION COMMISSION OF INDIA", 200, 30, 34), ("ELECTOR PHOTO IDENTITY CARD", 230, 80, 28),
                 (TEST_EPIC, 330, 150, 36), ("Elector's Name: SAMPLE PERSON", 330, 240, 28),
                 ("Father's Name: SAMPLE PARENT", 330, 295, 28), ("Sex: Female", 330, 350, 28),
                 ("Date of Birth: 14/08/1990", 330, 405, 28)]
        return (245, 245, 250), items, mono
    # not an identity document
    return (255, 255, 255), [("SAMPLE SHOP RECEIPT", 300, 100, 40), ("2 x TEA 40.00", 300, 200, 32),
                             ("THANK YOU FOR VISITING", 300, 300, 32)], mono


def render_card(doc_type: str, side: str = "FRONT", **kw) -> Image.Image:
    colour, items, mono = layout(doc_type, side, **kw)
    card = Image.new("RGB", (CARD_W, CARD_H), colour)
    d = ImageDraw.Draw(card)
    d.rectangle([0, 0, CARD_W - 1, CARD_H - 1], outline=(120, 120, 120), width=4)
    if side == "FRONT" and doc_type != "OTHER":
        box = {"PAN": [740, 150, 940, 400], "PASSPORT": [60, 75, 280, 340]}.get(doc_type, [60, 150, 280, 420])
        d.rectangle(box, fill=(200, 200, 205), outline=(150, 150, 150))  # photo placeholder (no face)
    for text, x, y, size in items:
        d.text((x, y), text, fill=(20, 20, 30), font=_font(size))
    for text, x, y, size in mono:
        d.text((x, y), text, fill=(10, 10, 10), font=_font(size, mono=True))
    return card


def _place(card: Image.Image) -> Image.Image:
    canvas = Image.new("RGB", (CANVAS_W, CANVAS_H), (70, 62, 55))
    canvas.paste(card, ((CANVAS_W - CARD_W) // 2, (CANVAS_H - CARD_H) // 2))
    return canvas


def degrade(img: Image.Image, variant: str) -> Image.Image:
    rng = np.random.default_rng(7)
    if variant == "clean":
        return img
    if variant == "blur":
        return img.filter(ImageFilter.GaussianBlur(3))
    if variant == "dark":
        return Image.fromarray((np.asarray(img, dtype=np.float32) * 0.25).astype(np.uint8))
    if variant == "glare":
        a = np.asarray(img, dtype=np.float32)
        yy, xx = np.mgrid[0:a.shape[0], 0:a.shape[1]]
        spot = np.exp(-(((xx - a.shape[1] * 0.55) ** 2) + ((yy - a.shape[0] * 0.45) ** 2)) / (2 * 140.0 ** 2))
        return Image.fromarray(np.clip(a + spot[..., None] * 230, 0, 255).astype(np.uint8))
    if variant == "rotated":
        return img.rotate(8, expand=True, fillcolor=(70, 62, 55))
    if variant == "perspective":
        w, h = img.size
        # map output quad -> input quad (PIL perspective coefficients)
        src = [(0, 0), (w, 0), (w, h), (0, h)]
        dst = [(60, 40), (w - 20, 0), (w - 80, h - 30), (10, h)]
        return img.transform((w, h), Image.Transform.PERSPECTIVE, _coeffs(dst, src), Image.Resampling.BICUBIC,
                             fillcolor=(70, 62, 55))
    if variant == "lowres":
        small = img.resize((img.width // 4, img.height // 4), Image.Resampling.BILINEAR)
        return small
    if variant == "noise":
        a = np.asarray(img, dtype=np.float32) + rng.normal(0, 28, (img.height, img.width, 3))
        return Image.fromarray(np.clip(a, 0, 255).astype(np.uint8))
    if variant == "jpeg":
        buf = io.BytesIO()
        img.save(buf, "JPEG", quality=12)
        return Image.open(io.BytesIO(buf.getvalue())).convert("RGB")
    raise ValueError(variant)


def _coeffs(pa, pb):
    m = []
    for (x, y), (u, v) in zip(pa, pb):
        m.append([x, y, 1, 0, 0, 0, -u * x, -u * y])
        m.append([0, 0, 0, x, y, 1, -v * x, -v * y])
    a = np.array(m, dtype=np.float64)
    b = np.array(pb, dtype=np.float64).reshape(8)
    return np.linalg.solve(a, b).tolist()


def card_image(doc_type: str, side: str = "FRONT", variant: str = "clean", **kw) -> Image.Image:
    return degrade(_place(render_card(doc_type, side, **kw)), variant)


def card_bytes(doc_type: str, side: str = "FRONT", variant: str = "clean", fmt: str = "JPEG", **kw) -> bytes:
    buf = io.BytesIO()
    card_image(doc_type, side, variant, **kw).save(buf, fmt, **({"quality": 90} if fmt == "JPEG" else {}))
    return buf.getvalue()


if __name__ == "__main__":
    out = Path(sys.argv[1])
    out.mkdir(parents=True, exist_ok=True)
    for t in ("AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID"):
        for s in (("FRONT",) if t == "PAN" else ("FRONT", "BACK")):
            for v in VARIANTS:
                (out / f"{t.lower()}_{s.lower()}_{v}.jpg").write_bytes(card_bytes(t, s, v))
    print(f"written to {out}")
