"""Text helpers for OCR output: label matching, value location, OCR confusion repair, dates."""
from __future__ import annotations

import re
from dataclasses import dataclass
from datetime import date
from typing import Iterable, Optional

from modules.ocr.engines import OcrLine

# Characters a recogniser commonly confuses, keyed by the class that is expected at a position.
TO_DIGIT = str.maketrans({"O": "0", "o": "0", "Q": "0", "D": "0", "I": "1", "l": "1", "|": "1", "i": "1", "L": "1",
                          "Z": "2", "z": "2", "S": "5", "s": "5", "B": "8", "G": "6", "b": "6", "T": "7", "g": "9", "q": "9"})
TO_ALPHA = str.maketrans({"0": "O", "1": "I", "2": "Z", "5": "S", "8": "B", "6": "G", "7": "T", "4": "A"})


def fix_by_shape(token: str, shape: str) -> Optional[str]:
    """Repair ``token`` to match ``shape`` ('A' = letter, '9' = digit). None if a position cannot be repaired."""
    if len(token) != len(shape):
        return None
    out = []
    for ch, kind in zip(token.upper() if shape.count("A") else token, shape):
        if kind == "9":
            ch = ch.translate(TO_DIGIT)
            if not ch.isdigit():
                return None
        else:
            ch = ch.upper().translate(TO_ALPHA)
            if not ("A" <= ch <= "Z"):
                return None
        out.append(ch)
    return "".join(out)


def _alias_regex(alias: str) -> re.Pattern:
    chars = [re.escape(c) for c in alias.upper() if c.isalnum()]
    body = r"[^A-Za-z0-9]{0,3}".join(chars)
    return re.compile(rf"(?<![A-Za-z0-9]){body}(?![A-Za-z])", re.IGNORECASE)


_ALIAS_CACHE: dict[str, re.Pattern] = {}


def alias_regex(alias: str) -> re.Pattern:
    if alias not in _ALIAS_CACHE:
        _ALIAS_CACHE[alias] = _alias_regex(alias)
    return _ALIAS_CACHE[alias]


@dataclass(frozen=True)
class LabelHit:
    index: int
    remainder: str  # text after the label on the same line, separators stripped


def match_label(text: str, aliases: Iterable[str]) -> Optional[str]:
    """Return the remainder after the label if the line starts with one of ``aliases``.

    A bilingual prefix ending in '/' (e.g. regional-script label + ' / Name') is allowed; any other letters
    before the label mean it is a different label (e.g. "Father's Name" is not "Name").
    """
    best: Optional[tuple[int, str]] = None
    for alias in aliases:
        m = alias_regex(alias).search(text)
        if not m:
            continue
        prefix = text[: m.start()]
        if re.search(r"[A-Za-z0-9]", prefix) and not prefix.rstrip().endswith("/"):
            continue
        length = m.end() - m.start()
        if best is None or length > best[0]:  # prefer the longest alias ("DATE OF BIRTH" over "DOB")
            best = (length, text[m.end():].lstrip(" :;.-_|/)]").strip())
    return None if best is None else best[1]


class Lines:
    """OCR lines of one image, in reading order, with helpers to find labelled values."""

    def __init__(self, lines: list[OcrLine], all_aliases: Iterable[str] = ()):
        self.lines = lines
        self.all_aliases = tuple(all_aliases)

    def __len__(self) -> int:
        return len(self.lines)

    def is_label(self, i: int) -> bool:
        rem = match_label(self.lines[i].text, self.all_aliases)
        return rem is not None and not re.search(r"[A-Za-z0-9]", rem)

    def find_label(self, aliases: Iterable[str], start: int = 0) -> Optional[LabelHit]:
        for i in range(start, len(self.lines)):
            rem = match_label(self.lines[i].text, aliases)
            if rem is not None:
                return LabelHit(i, rem)
        return None

    def below(self, i: int) -> Optional[int]:
        """Index of the value under label ``i``: nearest line below that overlaps horizontally, else next line."""
        lab = self.lines[i]
        h = max(lab.height, 1.0)
        best, best_d = None, None
        for j, ln in enumerate(self.lines):
            if j == i or ln.cy <= lab.cy + 0.4 * h or ln.y0 - lab.y1 > 3.0 * h:
                continue
            if ln.x1 < lab.x0 - h or ln.x0 > lab.x1 + 2 * h:
                continue
            d = ln.y0 - lab.y1
            if best_d is None or d < best_d:
                best, best_d = j, d
        if best is not None and not self.is_label(best):
            # On a skewed page the next field's value can sit closer than its own label: never reach past a label.
            between = any(k not in (i, best) and lab.cy < ln.cy < self.lines[best].cy and ln.x0 <= lab.x1
                          and ln.x1 >= lab.x0 and self.is_label(k) for k, ln in enumerate(self.lines))
            return None if between else best
        if best is not None:
            return None  # the line underneath is another label: the value is missing
        nxt = i + 1
        while nxt < len(self.lines) and self.is_label(nxt):
            nxt += 1
        return nxt if nxt < len(self.lines) else None

    def value_for(self, aliases: Iterable[str]) -> Optional[tuple[str, float, int]]:
        """(value text, ocr score, line index) for a labelled value on the same line or below."""
        hit = self.find_label(aliases)
        if hit is None:
            return None
        if re.search(r"[A-Za-z0-9]", hit.remainder):
            return hit.remainder, self.lines[hit.index].score, hit.index
        j = self.below(hit.index)
        if j is None or self.is_label(j):
            return None
        return self.lines[j].text.strip(), self.lines[j].score, j


DATE_RE = re.compile(r"(?<![0-9])([0-3OIl]?[0-9OIlDSB])\s?[/\-.]\s?([01OIl]?[0-9OIlSB])\s?[/\-.]\s?((?:19|20)[0-9OIlSB]{2})(?![0-9])")


def find_date(text: str) -> Optional[str]:
    """First dd/mm/yyyy (or - .) in ``text`` as ISO yyyy-mm-dd; None if absent or impossible."""
    for m in DATE_RE.finditer(text):
        d, mo, y = (g.translate(TO_DIGIT) for g in m.groups())
        try:
            return date(int(y), int(mo), int(d)).isoformat()
        except ValueError:
            continue
    return None


def find_all_dates(text: str) -> list[str]:
    out = []
    for m in DATE_RE.finditer(text):
        d, mo, y = (g.translate(TO_DIGIT) for g in m.groups())
        try:
            out.append(date(int(y), int(mo), int(d)).isoformat())
        except ValueError:
            pass
    return out


def clean_name(text: str) -> str:
    """Upper-case, keep letters/space/.'-; collapse whitespace."""
    t = re.sub(r"[^A-Za-z .'\-]", " ", text).upper()
    return re.sub(r"\s+", " ", t).strip(" .-'")


def looks_like_name(text: str, stop_words: Iterable[str] = ()) -> bool:
    t = text.strip().upper()
    if not re.fullmatch(r"[A-Z][A-Z .'\-]{1,79}", t) or len(t.replace(" ", "")) < 3:
        return False
    return not any(w in t for w in stop_words)


def normalise_gender(text: str) -> Optional[str]:
    t = text.upper()
    if re.search(r"\bTRANSGENDER\b", t):
        return "TRANSGENDER"
    if re.search(r"\bFEMALE\b", t):
        return "FEMALE"
    if re.search(r"\bMALE\b", t):
        return "MALE"
    return None
