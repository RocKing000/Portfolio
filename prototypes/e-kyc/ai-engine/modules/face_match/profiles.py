"""Versioned portrait-location settings (``portrait_profiles.json``; override with EKYC_AI_PORTRAIT_PROFILES).

The version reported with every observation is the declared one plus a hash of the file's contents, so an edited file can never
be mistaken for the reviewed one. A file that cannot be read or is incomplete is refused: nothing is measured on guessed values.
"""
from __future__ import annotations

import hashlib
import json
from dataclasses import dataclass
from functools import lru_cache
from pathlib import Path

from app.core.config import settings

_DEFAULT_PATH = Path(__file__).with_name("portrait_profiles.json")


@dataclass(frozen=True)
class Quality:
    min_face_width_px: int
    min_sharpness: float
    min_brightness: float
    max_brightness: float
    max_glare_ratio: float
    max_roll_deg: float


@dataclass(frozen=True)
class Profile:
    name: str
    min_page_aspect: float
    min_face_height: float
    max_face_height: float
    regions: tuple[tuple[float, float, float, float], ...]  # x0, x1, y0, y1 of the face centre
    any_rival_is_ambiguous: bool = False  # a second comparable face anywhere on the page, not only inside a region

    def contains(self, cx: float, cy: float, face_height: float) -> bool:
        return self.min_face_height <= face_height <= self.max_face_height and any(
            x0 <= cx <= x1 and y0 <= cy <= y1 for x0, x1, y0, y1 in self.regions)


@dataclass(frozen=True)
class ProfileSet:
    version: str
    quality: Quality
    profiles: dict[str, Profile]

    def for_type(self, document_type: str) -> Profile:
        return self.profiles.get(document_type.upper(), self.profiles["DEFAULT"])


def load(path: Path) -> ProfileSet:
    doc = json.loads(path.read_bytes())
    q = doc["quality"]
    quality = Quality(int(q["minFaceWidthPx"]), float(q["minSharpness"]), float(q["minBrightness"]), float(q["maxBrightness"]),
                      float(q["maxGlareRatio"]), float(q["maxRollDeg"]))
    profiles = {}
    for name, p in doc["profiles"].items():
        regions = tuple((float(r["x"][0]), float(r["x"][1]), float(r["y"][0]), float(r["y"][1])) for r in p["regions"])
        if not regions or any(not (0 <= x0 < x1 <= 1 and 0 <= y0 < y1 <= 1) for x0, x1, y0, y1 in regions):
            raise ValueError(f"portrait profile {name}: regions must be fractions of the page")
        profiles[name] = Profile(name, float(p["minPageAspect"]), float(p["minFaceHeight"]), float(p["maxFaceHeight"]), regions,
                                  bool(p.get("anyRivalIsAmbiguous", False)))
    missing = {"PASSPORT", "AADHAAR", "PAN", "DEFAULT"} - set(profiles)
    if missing:
        raise ValueError(f"portrait profiles missing: {sorted(missing)}")
    digest = hashlib.sha256(json.dumps(doc, sort_keys=True).encode()).hexdigest()[:8]
    return ProfileSet(f"{doc['version']}+{digest}", quality, profiles)


@lru_cache(maxsize=1)
def current() -> ProfileSet:
    return load(Path(settings.portrait_profiles) if settings.portrait_profiles else _DEFAULT_PATH)
