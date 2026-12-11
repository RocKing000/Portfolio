"""Tier B generator: MOCK_DOCUMENT_ROBUSTNESS pages.

These are project-drawn mock identity pages with fictitious values and a conspicuous SPECIMEN banner.  They are NOT Indian passport
layouts: the three templates (MOCK_A/B/C) are arbitrary arrangements chosen only so that splitting by template is possible.  No security
artwork, no portrait, no Indian-layout geometry.  Degradations reuse the existing generator in tests/fixtures/synthetic_cards.py.
"""
from __future__ import annotations

import io
from typing import Any

from PIL import Image, ImageDraw

from tests.fixtures.synthetic_cards import CARD_H, CARD_W, _font, _place, degrade

from . import td3_cases

VARIANTS = ("clean", "blur", "dark", "glare", "rotated", "perspective", "lowres", "noise", "jpeg")
BANNER = "SPECIMEN - SYNTHETIC MOCK PAGE - NOT A PASSPORT"
TEMPLATES = {"MOCK_A": "train", "MOCK_B": "calibration", "MOCK_C": "locked_test"}

# fictitious image persons: (surname, given names, number, dob YYMMDD, sex, expiry YYMMDD, template)
IMG_PERSONS = [
    ("IMGSURNAMEA", "IMGFIRSTA MIDA", "Z2000001", "880314", "F", "310101", "MOCK_A"),
    ("IMGSURNAMEB", "IMGFIRSTB", "Z2000002", "751122", "M", "290630", "MOCK_A"),
    ("IMGSURNAMEC", "IMGFIRSTC", "Z2000003", "990805", "F", "330915", "MOCK_A"),
    ("IMGSURNAMED", "IMGFIRSTD MIDD", "Z2000004", "820930", "M", "300415", "MOCK_A"),
    ("IMGSURNAMEE", "IMGFIRSTE", "Z2000005", "930101", "F", "320820", "MOCK_B"),
    ("IMGSURNAMEF", "IMGFIRSTF", "Z2000006", "700606", "M", "271105", "MOCK_B"),
    ("IMGSURNAMEG", "IMGFIRSTG MIDG", "Z2000007", "850419", "F", "330302", "MOCK_C"),
    ("IMGSURNAMEH", "IMGFIRSTH", "Z2000008", "790911", "M", "290727", "MOCK_C"),
]


def _ddmmyyyy(yymmdd: str, century: str) -> str:
    return f"{yymmdd[4:]}/{yymmdd[2:4]}/{century}{yymmdd[:2]}"


def truth(i: int, *, tamper: str | None = None) -> dict[str, Any]:
    s, g, n, d, x, e, tpl = IMG_PERSONS[i]
    l1, l2 = td3_cases.build(0, surname=s, given=g, number=n, dob=d, sex=x, exp=e)
    viz = {"passportNumber": n, "surname": s, "givenNames": g, "nationality": "INDIAN", "sex": x,
           "dateOfBirth": _ddmmyyyy(d, "19"), "placeOfBirth": "TESTVILLE", "dateOfIssue": "01/08/2021", "placeOfIssue": "TESTCITY",
           "dateOfExpiry": _ddmmyyyy(e, "20")}
    mrz_truth = {"line1": l1, "line2": l2}
    if tamper == "number":      # the VIZ number differs from the MRZ: a VIZ/MRZ disagreement by construction
        viz["passportNumber"] = n[:-1] + str((int(n[-1]) + 1) % 10)
    return {"template": tpl, "viz": viz, "mrz": mrz_truth, "tamper": tamper}


ROWS = [("Passport No.", "passportNumber"), ("Surname", "surname"), ("Given Name(s)", "givenNames"), ("Nationality", "nationality"),
        ("Sex", "sex"), ("Date of Birth", "dateOfBirth"), ("Place of Birth", "placeOfBirth"), ("Date of Issue", "dateOfIssue"),
        ("Place of Issue", "placeOfIssue"), ("Date of Expiry", "dateOfExpiry")]


def render(t: dict[str, Any]) -> Image.Image:
    img = Image.new("RGB", (CARD_W, CARD_H), (236, 232, 222))
    d = ImageDraw.Draw(img)
    d.rectangle([0, 0, CARD_W - 1, CARD_H - 1], outline=(120, 120, 120), width=4)
    d.text((40, 14), BANNER, fill=(160, 20, 20), font=_font(26))
    viz, tpl = t["viz"], t["template"]
    if tpl == "MOCK_A":                      # label left, value right, one column
        for k, (label, key) in enumerate(ROWS):
            y = 62 + k * 38
            d.text((50, y), label, fill=(60, 60, 70), font=_font(22))
            d.text((330, y - 3), str(viz[key]), fill=(15, 15, 25), font=_font(28))
        my = 470
    elif tpl == "MOCK_B":                    # label above value, two columns
        for k, (label, key) in enumerate(ROWS):
            col, row = k % 2, k // 2
            x, y = 50 + col * 470, 66 + row * 78
            d.text((x, y), label, fill=(60, 60, 70), font=_font(20))
            d.text((x, y + 26), str(viz[key]), fill=(15, 15, 25), font=_font(30))
        my = 482
    else:                                    # MOCK_C: label right of a narrower value column, larger type
        for k, (label, key) in enumerate(ROWS):
            y = 64 + k * 38
            d.text((50, y - 3), str(viz[key]), fill=(15, 15, 25), font=_font(28))
            d.text((560, y), label, fill=(60, 60, 70), font=_font(22))
        my = 474
    d.text((40, my), t["mrz"]["line1"], fill=(10, 10, 10), font=_font(30, mono=True))
    d.text((40, my + 52), t["mrz"]["line2"], fill=(10, 10, 10), font=_font(30, mono=True))
    return img


def image_bytes(t: dict[str, Any], variant: str) -> bytes:
    pic = degrade(_place(render(t)), variant)
    buf = io.BytesIO()
    pic.save(buf, "JPEG", quality=90)
    return buf.getvalue()


def malformed() -> list[tuple[str, bytes, str]]:
    """(id, bytes, description): inputs the pipeline must reject cleanly, never crash on."""
    good = image_bytes(truth(0), "clean")
    tiny = io.BytesIO()
    Image.new("RGB", (10, 10), (255, 255, 255)).save(tiny, "JPEG")
    return [("empty", b"", "zero bytes"), ("text", b"this is not an image\n" * 20, "plain text"),
            ("truncated-jpeg", good[:700], "JPEG cut after 700 bytes"), ("jpeg-header-garbage", b"\xff\xd8\xff" + bytes(range(256)) * 8, "JPEG magic then garbage"),
            ("png-header-garbage", b"\x89PNG\r\n\x1a\n" + bytes(range(256)) * 8, "PNG magic then garbage"),
            ("tiny-10x10", tiny.getvalue(), "decodes but below the minimum size"), ("gif", b"GIF89a" + b"\x00" * 200, "unsupported format")]
