"""Layout renderer for the synthetic corpus. Ground truth (values and boxes) comes from the renderer itself.

Provenance of every layout is recorded: ``source-derived`` means the field set / arrangement follows an official
specification listed in docs/ocr/OCR_SOURCE_REGISTER.md; ``project-synthetic`` means the project invented the
arrangement (official layout not obtained) and it must not be described as a real layout.
All images carry a visible SPECIMEN band and a faint diagonal watermark.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Optional

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

from .people import ddmmyyyy

HINDI_DIR = Path(__file__).resolve().parents[2] / "datasets" / "synthetic" / "_hindi_cache"
FONT_DIRS = ["", "C:/Windows/Fonts/"]
Poly = list[list[float]]


def _font(size: int, *, bold: bool = False, mono: bool = False) -> ImageFont.FreeTypeFont:
    names = ["consola.ttf"] if mono else (["arialbd.ttf"] if bold else ["arial.ttf"])
    for n in names + ["DejaVuSansMono.ttf" if mono else "DejaVuSans.ttf"]:
        for d in FONT_DIRS:
            try:
                return ImageFont.truetype(d + n, size)
            except OSError:
                continue
    return ImageFont.load_default(size=size)


def hindi_id(text: str, size: int) -> str:
    import hashlib
    return hashlib.sha1(f"{size}|{text}".encode("utf-8")).hexdigest()[:16]


@dataclass
class Canvas:
    w: int
    h: int
    bg: tuple[int, int, int]
    img: Image.Image = None  # type: ignore[assignment]
    fields: list[dict] = field(default_factory=list)
    regions: list[dict] = field(default_factory=list)
    qrs: list[dict] = field(default_factory=list)
    mrz: Optional[dict] = None
    needed_hindi: set = field(default_factory=set)

    def __post_init__(self):
        self.img = Image.new("RGB", (self.w, self.h), self.bg)
        self.d = ImageDraw.Draw(self.img)
        self.d.rectangle([0, 0, self.w - 1, self.h - 1], outline=(120, 120, 120), width=4)

    @staticmethod
    def _poly(x0, y0, x1, y1) -> Poly:
        return [[x0, y0], [x1, y0], [x1, y1], [x0, y1]]

    def text(self, x: int, y: int, s: str, size: int, *, field: Optional[str] = None, gt: Optional[str] = None,
             bold: bool = False, mono: bool = False, fill=(20, 20, 30), kind: str = "text") -> None:
        f = _font(size, bold=bold, mono=mono)
        self.d.text((x, y), s, fill=fill, font=f)
        l, t, r, b = self.d.textbbox((x, y), s, font=f)
        poly = self._poly(l, t, r, b)
        if field:
            self.fields.append({"name": field, "value": gt if gt is not None else s, "printed": s, "polygon": poly})
        else:
            self.regions.append({"kind": kind, "text": s, "polygon": poly})

    def hindi(self, x: int, y: int, s: str, size: int, *, field: Optional[str] = None) -> None:
        """Pre-shaped Devanagari (GDI+). The text is ground truth for the 'hindi' region."""
        self.needed_hindi.add((s, size))
        p = HINDI_DIR / f"{hindi_id(s, size)}.png"
        if not p.exists():
            raise FileNotFoundError(f"Hindi render missing for {s!r}; run the build with the Hindi pre-render step")
        im = Image.open(p).convert("RGBA")
        self.img.paste(im, (x, y), im)
        self.regions.append({"kind": "hindi", "text": s, "polygon": self._poly(x, y, x + im.width, y + im.height)})

    def photo(self, box: tuple[int, int, int, int]) -> None:
        self.d.rectangle(box, fill=(205, 205, 210), outline=(150, 150, 150))
        self.d.text((box[0] + 12, box[1] + 10), "PHOTO", fill=(120, 120, 130), font=_font(18))
        self.regions.append({"kind": "photo", "text": "", "polygon": self._poly(*box)})

    def emblem(self, box: tuple[int, int, int, int]) -> None:
        self.d.ellipse(box, outline=(90, 90, 100), width=3)

    def qr(self, x: int, y: int, size: int, payload: str) -> None:
        enc = cv2.QRCodeEncoder.create().encode(payload)
        q = cv2.resize(enc, (size, size), interpolation=cv2.INTER_NEAREST)
        border = max(8, size // 12)
        qim = Image.fromarray(np.pad(q, border, constant_values=255)).convert("RGB")
        self.img.paste(qim, (x, y))
        self.qrs.append({"payload": payload, "polygon": self._poly(x, y, x + qim.width, y + qim.height)})

    def mrz_lines(self, x: int, y: int, lines: tuple[str, str], size: int = 34) -> None:
        f = _font(size, mono=True)
        boxes = []
        for i, ln in enumerate(lines):
            yy = y + i * (size + 14)
            self.d.text((x, yy), ln, fill=(10, 10, 10), font=f)
            boxes.append(self.d.textbbox((x, yy), ln, font=f))
        l = min(b[0] for b in boxes); t = min(b[1] for b in boxes); r = max(b[2] for b in boxes); b_ = max(b[3] for b in boxes)
        self.mrz = {"lines": list(lines), "polygon": self._poly(l, t, r, b_)}

    def finish(self) -> None:
        d = self.d
        d.rectangle([4, self.h - 30, self.w - 5, self.h - 5], fill=(255, 235, 235))
        d.text((14, self.h - 27), "SPECIMEN - SYNTHETIC TEST DOCUMENT - NOT A VALID DOCUMENT", fill=(190, 30, 30), font=_font(16, bold=True))
        wm = Image.new("RGBA", (self.w, self.h), (0, 0, 0, 0))
        ImageDraw.Draw(wm).text((self.w * 0.18, self.h * 0.42), "SPECIMEN", fill=(200, 60, 60, 38), font=_font(int(self.h * 0.16), bold=True))
        wm = wm.rotate(18, resample=Image.Resampling.BICUBIC)
        self.img = Image.alpha_composite(self.img.convert("RGBA"), wm).convert("RGB")


# Layouts. Each: fn(person, opts) -> Canvas for one side.  EXPECT: fields are collected from Canvas.fields.
def iso(d) -> str:
    return d.isoformat()


def _lang(p: dict) -> str:
    return "en+hi" if p["seed"] % 2 == 0 else "en"


def aadhaar_letter_front(p) -> Canvas:  # project-synthetic
    c = Canvas(1000, 700, (252, 252, 248))
    c.text(40, 30, "Government of India", 34, bold=True)
    c.text(40, 80, "Unique Identification Authority of India", 24)
    c.text(40, 150, "To", 22)
    c.text(40, 185, p["name"], 30, field="name")
    c.text(40, 230, f"S/O: {p['relative']}", 26)
    c.text(40, 270, f"{p['house']}, {p['area']}", 26)
    c.text(40, 305, f"{p['city']}, {p['state']} - {p['pin']}", 26)
    c.qr(700, 140, 220, f"SYNTHETIC-SPECIMEN-AADHAAR-LETTER-{p['seed']}")
    dob = f"DOB: {ddmmyyyy(p['dob'])}"
    c.text(40, 390, dob, 28, field="dateOfBirth", gt=iso(p["dob"]))
    c.text(40, 435, p["gender"].capitalize(), 28, field="gender", gt=p["gender"])
    c.text(300, 540, f"XXXX XXXX {p['last4']}", 52, bold=True, field="aadhaarNumber", gt=f"XXXXXXXX{p['last4']}")
    c.text(40, 620, "Your Aadhaar No. :", 22)
    return c


def aadhaar_pvc_front(p) -> Canvas:  # project-synthetic (PVC features described by UIDAI: QR, microtext, ghost image, guilloche)
    c = Canvas(1000, 630, (245, 247, 252))
    c.text(300, 20, "Government of India", 32, bold=True)
    if _lang(p) == "en+hi":
        c.hindi(300, 58, "भारत सरकार", 28)
    c.photo((50, 130, 270, 410))
    c.text(300, 150, p["name"], 36, bold=True, field="name")
    if _lang(p) == "en+hi":
        c.hindi(300, 198, p["name_hi"], 30)
    if p["seed"] % 5 == 0:
        c.text(300, 250, f"Year of Birth: {p['dob'].year}", 28, field="yearOfBirth", gt=str(p["dob"].year))
    else:
        c.text(300, 250, f"DOB: {ddmmyyyy(p['dob'])}", 28, field="dateOfBirth", gt=iso(p["dob"]))
    c.text(300, 295, p["gender"].capitalize() if _lang(p) == "en" else ("Female" if p["female"] else "Male"), 28,
           field="gender", gt=p["gender"])
    c.text(260, 480, f"XXXX XXXX {p['last4']}", 56, bold=True, field="aadhaarNumber", gt=f"XXXXXXXX{p['last4']}")
    c.text(300, 575, "Mera Aadhaar, Meri Pehchan", 22)
    return c


def aadhaar_pvc_back(p) -> Canvas:
    c = Canvas(1000, 630, (245, 247, 252))
    c.text(40, 30, "Address:", 28, bold=True)
    c.text(40, 75, f"S/O {p['relative']},", 28)
    c.text(40, 115, f"{p['house']}, {p['area']},", 28)
    c.text(40, 155, f"{p['city']}, {p['state']} {p['pin']}", 28)
    c.qr(680, 80, 240, f"SYNTHETIC-SPECIMEN-AADHAAR-PVC-{p['seed']}")
    c.text(40, 480, f"XXXX XXXX {p['last4']}", 44)
    c.text(40, 550, f"Issue Date: {ddmmyyyy(p['issue'])}", 22)
    c.fields.append({"name": "address", "value": f"S/O {p['relative']}, {p['address']}", "printed": "", "polygon": c._poly(40, 75, 600, 190)})
    return c


def eaadhaar_front(p) -> Canvas:
    c = Canvas(1000, 1000, (255, 255, 255))
    c.text(60, 40, "Aadhaar (e-Aadhaar, masked)", 34, bold=True)
    c.text(60, 100, "Government of India", 28)
    c.text(60, 190, p["name"], 34, bold=True, field="name")
    c.text(60, 250, f"DOB: {ddmmyyyy(p['dob'])}", 28, field="dateOfBirth", gt=iso(p["dob"]))
    c.text(60, 300, p["gender"].capitalize(), 28, field="gender", gt=p["gender"])
    c.text(60, 360, f"Address: {p['house']}, {p['area']},", 26)
    c.text(60, 395, f"{p['city']}, {p['state']} {p['pin']}", 26)
    c.text(60, 520, f"XXXX XXXX {p['last4']}", 60, bold=True, field="aadhaarNumber", gt=f"XXXXXXXX{p['last4']}")
    c.qr(640, 160, 260, f"SYNTHETIC-SPECIMEN-EAADHAAR-{p['seed']}")
    c.text(60, 700, "Digitally signed copy (specimen: no signature)", 22)
    return c


def pan_old(p) -> Canvas:  # project-synthetic
    c = Canvas(1000, 630, (225, 235, 245))
    c.text(60, 30, "INCOME TAX DEPARTMENT", 34, bold=True)
    c.text(660, 30, "GOVT. OF INDIA", 28)
    c.text(60, 110, "Permanent Account Number", 26)
    c.text(60, 150, p["pan"], 44, bold=True, field="panNumber")
    c.text(60, 235, "Name", 22)
    c.text(60, 265, p["name"], 32, field="name")
    c.text(60, 330, "Father's Name", 22)
    c.text(60, 360, p["relative"], 32, field="fatherName")
    c.text(60, 425, "Date of Birth", 22)
    c.text(60, 455, ddmmyyyy(p["dob"]), 32, field="dateOfBirth", gt=iso(p["dob"]))
    c.photo((740, 140, 940, 380))
    c.text(740, 400, "Signature", 20)
    return c


def pan_qr(p) -> Canvas:  # project-synthetic (QR present on PAN cards since 2017-18, per PIB statements)
    c = Canvas(1000, 630, (232, 238, 246))
    c.text(50, 28, "INCOME TAX DEPARTMENT", 32, bold=True)
    c.text(640, 28, "GOVT. OF INDIA", 28)
    c.text(50, 100, "Permanent Account Number Card", 26)
    c.text(50, 142, p["pan"], 46, bold=True, field="panNumber")
    c.photo((50, 230, 230, 440))
    c.text(260, 235, "Name", 20)
    c.text(260, 262, p["name"], 30, field="name")
    c.text(260, 315, "Father's Name", 20)
    c.text(260, 342, p["relative"], 30, field="fatherName")
    c.text(260, 395, "Date of Birth", 20)
    c.text(260, 422, ddmmyyyy(p["dob"]), 30, field="dateOfBirth", gt=iso(p["dob"]))
    c.qr(760, 220, 200, f"SYNTHETIC-SPECIMEN-PAN-{p['seed']}")
    c.text(50, 500, "Signature", 20)
    return c


def epan(p) -> Canvas:  # project-synthetic e-document look
    c = Canvas(1000, 800, (255, 255, 255))
    c.text(60, 40, "INCOME TAX DEPARTMENT        GOVT. OF INDIA", 30, bold=True)
    c.text(60, 100, "Permanent Account Number Card (e-PAN)", 28)
    c.text(60, 170, p["pan"], 48, bold=True, field="panNumber")
    c.text(60, 270, "Name", 22)
    c.text(60, 300, p["name"], 32, field="name")
    c.text(60, 370, "Father's Name", 22)
    c.text(60, 400, p["relative"], 32, field="fatherName")
    c.text(60, 470, "Date of Birth", 22)
    c.text(60, 500, ddmmyyyy(p["dob"]), 32, field="dateOfBirth", gt=iso(p["dob"]))
    c.qr(640, 250, 260, f"SYNTHETIC-SPECIMEN-EPAN-{p['seed']}")
    c.text(60, 680, "Digitally signed e-PAN (specimen: no signature)", 22)
    return c


def passport_first(p) -> Canvas:  # source-derived field set (MEA 2017 table) + ICAO TD3 MRZ; arrangement project-synthetic
    c = Canvas(1000, 720, (240, 238, 230))
    c.text(330, 18, "REPUBLIC OF INDIA", 34, bold=True)
    c.photo((50, 70, 290, 380))
    c.text(330, 70, "Type", 18); c.text(330, 92, "P", 26)
    c.text(450, 70, "Country Code", 18); c.text(450, 92, "IND", 26)
    c.text(700, 70, "Passport No.", 18); c.text(700, 92, p["passport"], 28, field="passportNumber")
    c.text(330, 140, "Surname", 18); c.text(330, 162, p["surname"], 28, field="surname")
    c.text(330, 210, "Given Name(s)", 18); c.text(330, 232, p["given"], 28, field="givenNames")
    c.fields.append({"name": "name", "value": f"{p['given']} {p['surname']}", "printed": "", "polygon": c._poly(330, 162, 700, 260)})
    c.text(330, 280, "Nationality", 18); c.text(330, 302, "INDIAN", 28, field="nationality")
    c.text(520, 280, "Sex", 18); c.text(520, 302, p["sex"], 28, field="sex")
    c.text(640, 280, "Date of Birth", 18); c.text(640, 302, ddmmyyyy(p["dob"]), 28, field="dateOfBirth", gt=iso(p["dob"]))
    c.text(330, 350, "Place of Birth", 18); c.text(330, 372, f"{p['city']}, {p['state']}", 26, field="placeOfBirth")
    c.text(330, 420, "Place of Issue", 18); c.text(330, 442, p["city"], 26, field="placeOfIssue")
    c.text(600, 420, "Date of Issue", 18); c.text(600, 442, ddmmyyyy(p["issue"]), 26, field="dateOfIssue", gt=iso(p["issue"]))
    c.text(800, 420, "Date of Expiry", 18); c.text(800, 442, ddmmyyyy(p["expiry"]), 26, field="dateOfExpiry", gt=iso(p["expiry"]))
    c.mrz_lines(30, 560, p["mrz"], 34)
    c.fields.append({"name": "mrzStatus", "value": "CHECK_DIGITS_VALID", "printed": "", "polygon": c.mrz["polygon"]})
    return c


def passport_last(p) -> Canvas:
    c = Canvas(1000, 720, (240, 238, 230))
    c.text(40, 30, "Name of Father / Legal Guardian", 18); c.text(40, 54, p["relative"], 28)
    c.text(40, 120, "Name of Mother", 18); c.text(40, 144, "SAMPLE MOTHER " + p["surname"], 28)
    c.text(40, 210, "Address", 18)
    c.text(40, 236, f"{p['house']}, {p['area']}", 26)
    c.text(40, 272, f"{p['city']}, {p['state']}, INDIA", 26)
    c.text(40, 308, f"PIN: {p['pin']}", 26)
    c.text(40, 420, "File No.", 18); c.text(40, 444, f"SPEC{p['seed']:06d}", 26)
    c.text(40, 560, p["passport"], 30, bold=True, field="passportNumber")
    c.fields[-1]["polygon"] = c._poly(40, 560, 260, 600)
    return c


def dl_form7_front(p) -> Canvas:  # source-derived field list (CMVR Form 7); arrangement project-synthetic
    c = Canvas(1000, 630, (250, 245, 235))
    c.text(30, 20, "MH", 24); c.emblem((420, 12, 480, 72))
    c.text(500, 22, "Driving Licence", 30, bold=True)
    c.text(30, 90, "DL No.", 20); c.text(30, 114, f"{p['dl'][:4]} {p['dl'][4:]}", 34, bold=True, field="licenceNumber", gt=p["dl"])
    c.photo((30, 170, 250, 390))
    c.text(280, 90, "Issue Date", 20); c.text(280, 114, ddmmyyyy(p["issue"]), 28, field="dateOfIssue", gt=iso(p["issue"]))
    c.text(480, 90, "Validity (NT)", 20); c.text(480, 114, ddmmyyyy(p["nt_valid"]), 28, field="validTill", gt=iso(p["nt_valid"]))
    if p["tr_valid"]:
        c.text(720, 90, "Validity (TR)", 20); c.text(720, 114, ddmmyyyy(p["tr_valid"]), 28)
    c.text(280, 175, "Name", 20); c.text(280, 198, p["name"], 28, field="name")
    c.text(280, 245, "Date of Birth", 20); c.text(280, 268, ddmmyyyy(p["dob"]), 28, field="dateOfBirth", gt=iso(p["dob"]))
    c.text(520, 245, "Blood Group", 20); c.text(520, 268, p["blood"], 28)
    c.text(700, 245, "Organ Donor", 20); c.text(700, 268, "NO", 28)
    c.text(280, 315, "Son/Daughter/Wife of", 20); c.text(280, 338, p["relative"], 28, field="relativeName")
    c.text(280, 385, "Address", 20); c.text(280, 408, f"{p['house']}, {p['area']},", 24)
    c.text(280, 440, f"{p['city']} {p['pin']}", 24)
    c.fields.append({"name": "address", "value": f"{p['house']}, {p['area']}, {p['city']} {p['pin']}", "printed": "", "polygon": c._poly(280, 408, 800, 470)})
    c.text(30, 480, "Date of First Issue", 18); c.text(30, 502, ddmmyyyy(p["issue"]), 24)
    c.text(700, 520, "Holder's Signature", 16)
    return c


def dl_form7_back(p) -> Canvas:
    c = Canvas(1000, 630, (235, 240, 250))
    c.text(30, 20, "DL No.", 18); c.text(30, 42, f"{p['dl'][:4]} {p['dl'][4:]}", 28)
    c.qr(700, 20, 200, f"SYNTHETIC-SPECIMEN-DL-{p['seed']}")
    c.text(30, 130, "Class of Vehicle     Code     Issued by     Date of Issue", 20)
    c.text(30, 165, "LMV MCWG", 26, field="vehicleClasses")
    c.text(300, 165, "MCWG", 24); c.text(430, 165, p["rto"], 24); c.text(700, 165, ddmmyyyy(p["issue"]), 24)
    c.text(30, 400, "Emergency Contact Number", 18); c.text(30, 424, "0000000000", 26)
    c.text(30, 480, "Licensing Authority", 18); c.text(30, 504, p["rto"], 26, field="issuingAuthority")
    c.text(700, 560, "Form 7 Rule 16(2)", 16)
    return c


def epic_pvc_front(p) -> Canvas:  # source-derived arrangement (ECI manual 14.3: emblem UL, EPIC no. below, photo left, details right, DOB or age)
    c = Canvas(1000, 630, (245, 248, 244))
    c.emblem((20, 14, 100, 94)); c.emblem((880, 14, 975, 94))
    c.text(140, 26, "ELECTION COMMISSION OF INDIA", 30, bold=True)
    c.text(30, 105, p["epic"], 36, bold=True, field="epicNumber")
    c.photo((30, 160, 260, 450))
    hi = _lang(p) == "en+hi"
    c.text(290, 150, "Elector's Name", 20)
    if hi: c.hindi(470, 146, "नाम", 24)
    c.text(290, 175, p["name"], 30, field="name")
    if hi: c.hindi(290, 215, p["name_hi"], 30)
    c.text(290, 275, "Relative's Name", 20)
    c.text(290, 300, p["relative"], 30, field="relativeName")
    if hi: c.hindi(290, 340, p["relative_hi"], 30)
    c.text(290, 400, "Gender", 20); c.text(290, 424, p["gender"].capitalize(), 28, field="gender", gt=p["gender"])
    if p["seed"] % 3 == 0:  # ECI: age is printed when DOB is not available
        c.text(520, 400, "Age as on 01-01-2026", 20); c.text(520, 424, str(p["age"]), 28, field="age", gt=str(p["age"]))
    else:
        c.text(520, 400, "Date of Birth", 20); c.text(520, 424, ddmmyyyy(p["dob"]), 28, field="dateOfBirth", gt=iso(p["dob"]))
    return c


def epic_pvc_back(p) -> Canvas:
    c = Canvas(1000, 630, (245, 248, 244))
    c.text(30, 20, "Facsimile signature of ERO", 16)
    c.qr(30, 70, 250, f"SYNTHETIC-SPECIMEN-EPIC-{p['seed']}")
    c.text(30, 400, p["epic"], 30)
    c.text(340, 80, "Address:", 22, bold=True)
    c.text(340, 118, f"{p['house']}, {p['area']},", 26)
    c.text(340, 152, f"{p['city']}, {p['state']} {p['pin']}", 26)
    c.fields.append({"name": "address", "value": f"{p['house']}, {p['area']}, {p['city']}, {p['state']} {p['pin']}", "printed": "", "polygon": c._poly(340, 118, 900, 190)})
    c.text(340, 260, "Electoral Registration Officer: DEMO ERO", 22)
    c.text(30, 560, "Voter Helpline No. 1950", 20)
    return c


def epic_old_front(p) -> Canvas:  # project-synthetic (older card: b/w photo; age common)
    c = Canvas(1000, 630, (238, 238, 240))
    c.text(150, 24, "ELECTION COMMISSION OF INDIA", 32, bold=True)
    c.text(280, 70, "IDENTITY CARD", 26)
    c.text(40, 110, p["epic"], 34, bold=True, field="epicNumber")
    c.photo((40, 170, 250, 440))
    c.text(290, 170, f"Elector's Name: {p['name']}", 28)
    c.fields.append({"name": "name", "value": p["name"], "printed": p["name"], "polygon": c._poly(290, 170, 800, 205)})
    c.text(290, 230, f"Father's Name: {p['relative']}", 28)
    c.fields.append({"name": "relativeName", "value": p["relative"], "printed": p["relative"], "polygon": c._poly(290, 230, 800, 265)})
    c.text(290, 290, f"Sex: {p['gender'].capitalize()}", 28)
    c.fields.append({"name": "gender", "value": p["gender"], "printed": "", "polygon": c._poly(290, 290, 500, 325)})
    c.text(290, 350, f"Age as on 01.01.2000: {2000 - p['dob'].year}", 28)
    return c


def epic_old_back(p) -> Canvas:
    c = Canvas(1000, 630, (238, 238, 240))
    c.text(40, 40, "Address:", 28, bold=True)
    c.text(40, 85, f"{p['house']}, {p['area']},", 28)
    c.text(40, 125, f"{p['city']}, {p['state']} {p['pin']}", 28)
    c.fields.append({"name": "address", "value": f"{p['house']}, {p['area']}, {p['city']}, {p['state']} {p['pin']}", "printed": "", "polygon": c._poly(40, 85, 800, 160)})
    c.text(40, 420, "Electoral Registration Officer", 24)
    return c


def other_receipt(p) -> Canvas:
    c = Canvas(900, 700, (255, 255, 255))
    c.text(260, 60, "SAMPLE SHOP RECEIPT", 36, bold=True)
    for i in range(5):
        c.text(120, 160 + i * 60, f"ITEM {i + 1} x {1 + i % 3}", 28); c.text(620, 160 + i * 60, f"{10 + p['seed'] % 7 * (i + 1)}.00", 28)
    c.text(260, 520, "THANK YOU FOR VISITING", 30)
    return c


def other_library(p) -> Canvas:
    c = Canvas(1000, 630, (230, 240, 230))
    c.text(60, 40, "TESTCITY PUBLIC LIBRARY", 36, bold=True)
    c.text(60, 130, "Member card", 26)
    c.text(60, 200, p["name"], 32)
    c.text(60, 260, f"Member No: LIB-{p['seed']:05d}", 28)
    c.photo((740, 120, 940, 360))
    return c


def other_school(p) -> Canvas:
    c = Canvas(1000, 630, (245, 235, 235))
    c.text(60, 40, "DEMO SENIOR SCHOOL", 36, bold=True)
    c.text(60, 120, "Student identity card", 26)
    c.text(60, 190, f"Name: {p['name']}", 30)
    c.text(60, 245, f"Class: {5 + p['seed'] % 8}", 28)
    c.text(60, 300, f"Admission No: {p['seed']:05d}", 28)
    c.photo((740, 120, 940, 360))
    return c


@dataclass(frozen=True)
class Layout:
    family: str
    doc_type: str  # catalogue key, or UNSUPPORTED for negatives
    version: str
    provenance: str  # source-derived | project-synthetic
    sources: tuple[str, ...]
    sides: tuple[tuple[str, Callable], ...]
    languages: tuple[str, ...] = ("en",)


LAYOUTS: list[Layout] = [
    Layout("AADHAAR_LETTER", "AADHAAR", "LETTER-V0", "project-synthetic", ("S-UIDAI-01", "S-UIDAI-05"), (("FRONT", aadhaar_letter_front),)),
    Layout("AADHAAR_PVC", "AADHAAR", "PVC-V0", "project-synthetic", ("S-UIDAI-01", "S-UIDAI-05"), (("FRONT", aadhaar_pvc_front), ("BACK", aadhaar_pvc_back)), ("en", "en+hi")),
    Layout("EAADHAAR", "AADHAAR", "EDOC-MASKED-V0", "project-synthetic", ("S-UIDAI-01",), (("FRONT", eaadhaar_front),)),
    Layout("PAN_OLD", "PAN", "OLD-V0", "project-synthetic", ("S-PAN-03",), (("FRONT", pan_old),)),
    Layout("PAN_QR", "PAN", "QR-V0", "project-synthetic", ("S-PAN-03",), (("FRONT", pan_qr),)),
    Layout("EPAN", "PAN", "EPAN-V0", "project-synthetic", ("S-PAN-03",), (("FRONT", epan),)),
    Layout("PASSPORT_BOOKLET", "PASSPORT", "BOOKLET-V1", "source-derived", ("S-PASS-04", "S-ICAO-01"), (("FRONT", passport_first), ("BACK", passport_last))),
    Layout("DL_FORM7", "DRIVING_LICENSE", "FORM7-CARD-V1", "source-derived", ("S-DL-01",), (("FRONT", dl_form7_front), ("BACK", dl_form7_back))),
    Layout("EPIC_PVC", "VOTER_ID", "PVC-V1", "source-derived", ("S-ECI-01",), (("FRONT", epic_pvc_front), ("BACK", epic_pvc_back)), ("en", "en+hi")),
    Layout("EPIC_OLD", "VOTER_ID", "OLD-V0", "project-synthetic", ("S-ECI-01",), (("FRONT", epic_old_front), ("BACK", epic_old_back))),
    Layout("OTHER_RECEIPT", "UNSUPPORTED", "NEG-RECEIPT", "project-synthetic", (), (("FRONT", other_receipt),)),
    Layout("OTHER_LIBRARY", "UNSUPPORTED", "NEG-LIBRARY", "project-synthetic", (), (("FRONT", other_library),)),
    Layout("OTHER_SCHOOL", "UNSUPPORTED", "NEG-SCHOOL", "project-synthetic", (), (("FRONT", other_school),)),
]
