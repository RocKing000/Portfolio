"""Masking of recognised full text before it leaves the processing service.

Two forms of every line are produced:

* ``text``        - as read, EXCEPT that an Aadhaar number or Virtual ID is masked here, always. A full Aadhaar number never
                    leaves this module in either form.
* ``masked_text`` - additionally masks other identification numbers (PAN, passport, file number, long digit runs) and
                    replaces MRZ lines. This is the form routine staff views use.

Nothing here logs or keeps text. Masking is pattern based: it also covers common OCR confusions (O/0, I/1, S/5, B/8), but it
cannot recognise an identifier that was read as something unrelated.
"""
from __future__ import annotations

import re
from dataclasses import dataclass
from typing import Iterable, Optional

from modules.field_extraction.text import fix_by_shape
from modules.ocr.engines import OcrLine

MRZ_PLACEHOLDER = "[MRZ line - masked]"
_D = r"[0-9OoQDIl|SsBZ]"  # a digit, or a character a recogniser confuses with one
_VID_RE = re.compile(rf"(?<![A-Za-z0-9]){_D}{{4}}(?:[ \-.]?{_D}{{4}}){{3}}(?![A-Za-z0-9])")
_AADHAAR_RE = re.compile(rf"(?<![A-Za-z0-9]){_D}{{4}}[ \-.]?{_D}{{4}}[ \-.]?{_D}{{4}}(?![A-Za-z0-9])")
_DATE_RE = re.compile(rf"(?<![0-9]){_D}{{1,2}}\s?[/\-.]\s?{_D}{{1,2}}\s?[/\-.]\s?{_D}{{4}}(?![0-9])")
_YEAR_CONTEXT_RE = re.compile(r"birth|yob|dob|year", re.IGNORECASE)
_TOKEN_RE = re.compile(r"[A-Za-z0-9]+")
_LONG_NUMBER_RE = re.compile(r"(?<![0-9])[0-9](?:[ \-]?[0-9]){6,}(?![0-9])")
_SHAPES = ("AAAAA9999A", "A9999999", "AA9999999999999")  # PAN, passport number, passport file / licence number


@dataclass(frozen=True)
class TextLine:
    order: int
    text: str
    masked_text: str
    score: float
    box: tuple[float, float, float, float]  # x0, y0, x1, y1 as fractions of the processed page image


def _real_digits(s: str) -> int:
    return sum(c.isdigit() for c in s)


def _last4(match: str) -> str:
    digits = re.sub(r"[^0-9OoQDIl|SsBZ]", "", match)
    return digits[-4:].translate(str.maketrans("OoQDIl|SsBZ", "00001115582"))


def mask_aadhaar_numbers(text: str) -> str:
    """Mask a Virtual ID completely and an Aadhaar-shaped number to its last 4 digits."""
    text = _VID_RE.sub(lambda m: "XXXX XXXX XXXX XXXX" if _real_digits(m.group(0)) >= 10 else m.group(0), text)
    return _AADHAAR_RE.sub(lambda m: f"XXXX XXXX {_last4(m.group(0))}" if _real_digits(m.group(0)) >= 8 else m.group(0), text)


def _mask_stray_digit_groups(text: str) -> str:
    """Aadhaar pages only: a number the detector split into pieces must not be re-assemblable from separate lines.
    Digit groups of 4 or more are hidden unless they are part of a date, a year next to a birth label, or a 6-digit PIN
    code inside a line that also has words. Groups already shown as a masked number's last 4 digits stay."""
    protected = [m.span() for m in _DATE_RE.finditer(text)]
    protected += [(m.start(1), m.end(1)) for m in re.finditer(r"XXXX XXXX ([0-9]{4})", text)]
    has_words = re.search(r"[A-Za-z]{3,}", text.replace("XXXX", "")) is not None

    def replace(m: re.Match) -> str:
        group = m.group(0)
        if any(a <= m.start() and m.end() <= b for a, b in protected):
            return group
        if len(group) == 4 and group[:2] in ("19", "20") and _YEAR_CONTEXT_RE.search(text):
            return group
        if len(group) == 6 and has_words:
            return group
        return "X" * len(group)

    return re.sub(rf"(?<![A-Za-z0-9]){_D}*[0-9]{_D}*(?<={_D}{{4}})(?![A-Za-z0-9])", replace, text)


def _looks_like_mrz(text: str) -> bool:
    c = re.sub(r"\s+", "", text.upper()).replace("«", "<").replace("‹", "<")
    return (c.count("<") >= 2 and len(c) >= 15) or (len(c) >= 40 and re.fullmatch(r"[A-Z0-9<]+", c) is not None
                                                   and _real_digits(c) >= 10)


def mask_identifiers(text: str, known: Iterable[str] = ()) -> str:
    """The routine-view form: ``text`` (already Aadhaar-masked) with other identification numbers reduced to 4 characters."""
    if _looks_like_mrz(text):
        return MRZ_PLACEHOLDER

    def hide(value: str) -> str:
        compact = re.sub(r"[^A-Za-z0-9]", "", value)
        keep = min(4, len(compact) // 2)
        return "X" * (len(compact) - keep) + compact[len(compact) - keep:]

    for value in sorted({re.sub(r"[^A-Z0-9]", "", k.upper()) for k in known if k}, key=len, reverse=True):
        if len(value) >= 6 and not value.startswith("XXXX"):
            pattern = r"[ \-]?".join(map(re.escape, value))
            text = re.sub(pattern, lambda m: hide(m.group(0)), text, flags=re.IGNORECASE)

    def shaped(m: re.Match) -> str:
        token = m.group(0)
        for shape in _SHAPES:
            if len(token) == len(shape) and _real_digits(token) >= shape.count("9") - 2 and fix_by_shape(token, shape):
                return hide(token)
        return token

    text = _TOKEN_RE.sub(shaped, text)
    return _LONG_NUMBER_RE.sub(lambda m: hide(m.group(0)) if _DATE_RE.fullmatch(m.group(0)) is None else m.group(0), text)


def build_lines(lines: list[OcrLine], width: int, height: int, *, aadhaar_page: bool,
                known_identifiers: Iterable[str] = ()) -> list[TextLine]:
    """Lines in reading order with both text forms and page-relative boxes."""
    known = tuple(known_identifiers)
    aadhaar_page = aadhaar_page or any("AADHAAR" in ln.text.upper() for ln in lines)

    def rel(v: float, size: int) -> float:
        return round(min(1.0, max(0.0, v / size)), 4) if size else 0.0

    out = []
    for order, ln in enumerate(lines):
        text = mask_aadhaar_numbers(ln.text)
        if aadhaar_page:
            text = _mask_stray_digit_groups(text)
        out.append(TextLine(order, text, mask_identifiers(text, known), round(float(ln.score), 4),
                            (rel(ln.x0, width), rel(ln.y0, height), rel(ln.x1, width), rel(ln.y1, height))))
    return out


def page_dims(shape: Optional[tuple[int, ...]]) -> tuple[int, int]:
    return (shape[1], shape[0]) if shape else (0, 0)
