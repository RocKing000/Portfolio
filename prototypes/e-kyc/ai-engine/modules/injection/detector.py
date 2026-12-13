"""Local injection / replay SIGNALS for one capture sequence. This is not injection detection.

What it can see: the same frame appearing twice, and capture times that no camera could produce (only when the caller
has them). What it cannot see: a virtual camera, a replaced media stream, a replayed video or a generated face. Those need
a trusted capture path or an approved provider, and neither exists.

So the outcome is never PASSED. No signal means INCONCLUSIVE, and a signal is a reason for a person to look, not a failure.
Capture times come from the client and are untrusted: odd values are a signal, normal values prove nothing.
Nothing is stored or logged; digests live only for the duration of the call.
"""
from __future__ import annotations

import hashlib
import io
import math
from dataclasses import dataclass, field
from typing import Sequence

from PIL import Image

from app.schemas.programme_contracts import CheckOutcome, InjectionAssessment, ProviderRef

DUPLICATE_FRAME = "DUPLICATE_FRAME"                    # byte-identical frames
DUPLICATE_PIXELS = "DUPLICATE_PIXELS"                  # different bytes, identical picture
UNDECODABLE_FRAME = "UNDECODABLE_FRAME"
TIMESTAMPS_INVALID = "TIMESTAMPS_INVALID"
TIMESTAMPS_NOT_INCREASING = "TIMESTAMPS_NOT_INCREASING"
IMPLAUSIBLE_FRAME_INTERVAL = "IMPLAUSIBLE_FRAME_INTERVAL"

# Untuned, and it changes no outcome: two frames under 4 ms apart would mean a camera faster than 240 frames a second.
MIN_PLAUSIBLE_INTERVAL_MS = 4.0

_PROVIDER = ProviderRef(provider="local-sequence-signals", version="1", simulated=False)


@dataclass(frozen=True)
class CaptureFrame:
    content: bytes = field(repr=False)
    captured_at_ms: float | None = None  # client-reported; None when not available


def _pixel_digest(content: bytes) -> str | None:
    try:
        with Image.open(io.BytesIO(content)) as img:
            rgb = img.convert("RGB")
            return hashlib.sha256(repr(rgb.size).encode() + rgb.tobytes()).hexdigest()
    except Exception:  # noqa: BLE001 - any decoder failure is reported as a signal, never raised
        return None


def _timing_signals(times: list[float]) -> set[str]:
    if not all(math.isfinite(t) for t in times):
        return {TIMESTAMPS_INVALID}
    found = set()
    for earlier, later in zip(times, times[1:]):
        if later <= earlier:
            found.add(TIMESTAMPS_NOT_INCREASING)
        elif later - earlier < MIN_PLAUSIBLE_INTERVAL_MS:
            found.add(IMPLAUSIBLE_FRAME_INTERVAL)
    return found


def assess_injection(frames: Sequence[CaptureFrame]) -> InjectionAssessment:
    """Frames in capture order. The caller bounds their number and size."""
    if not frames:
        return InjectionAssessment(outcome=CheckOutcome.UNAVAILABLE, signals=[], provider_ref=_PROVIDER,
                                   explanation="NO_FRAMES: there was no capture sequence to examine.")
    signals: set[str] = set()
    seen_bytes: set[bytes] = set()
    seen_pixels: set[str] = set()
    for frame in frames:
        if frame.content in seen_bytes:
            signals.add(DUPLICATE_FRAME)
            continue
        seen_bytes.add(frame.content)
        digest = _pixel_digest(frame.content)
        if digest is None:
            signals.add(UNDECODABLE_FRAME)
        elif digest in seen_pixels:
            signals.add(DUPLICATE_PIXELS)
        else:
            seen_pixels.add(digest)

    times = [f.captured_at_ms for f in frames if f.captured_at_ms is not None]
    timed = len(frames) > 1 and len(times) == len(frames)
    if timed:
        signals |= _timing_signals(times)

    explanation = ("Replay or injection signals were found; a person should examine this capture." if signals
                   else "No local signal was found. This does not show that the capture is genuine.")
    if not timed:
        explanation += " Frame timing was not checked."
    explanation += " Virtual cameras and injected streams are not detected."
    return InjectionAssessment(outcome=CheckOutcome.INCONCLUSIVE, signals=sorted(signals), explanation=explanation,
                               provider_ref=_PROVIDER)
