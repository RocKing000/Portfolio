"""Injection / replay signals on generated blocks of grey (no faces, no captures)."""
import io
import logging

import pytest
from PIL import Image

from app.schemas.programme_contracts import CheckOutcome
from modules.injection import detector as inj
from modules.injection.detector import CaptureFrame, assess_injection
from tests.logscan import emitted_text


def _frame(shade: int, at=None, **save) -> CaptureFrame:
    buf = io.BytesIO()
    Image.new("RGB", (80, 80), (shade, shade, shade)).save(buf, "PNG", **save)
    return CaptureFrame(buf.getvalue(), at)


def test_no_signal_is_inconclusive_never_a_pass():
    a = assess_injection([_frame(10, 0), _frame(20, 200), _frame(30, 400)])
    assert a.outcome is CheckOutcome.INCONCLUSIVE and a.signals == []
    assert "does not show that the capture is genuine" in a.explanation and "not checked" not in a.explanation
    assert not a.provider_ref.simulated


def test_no_frames_is_unavailable():
    assert assess_injection([]).outcome is CheckOutcome.UNAVAILABLE


def test_identical_bytes_and_identical_pixels_are_separate_signals():
    one = _frame(10)
    a = assess_injection([one, _frame(20), one])
    assert a.signals == [inj.DUPLICATE_FRAME] and a.outcome is CheckOutcome.INCONCLUSIVE
    recompressed = [_frame(10, compress_level=0), _frame(10, compress_level=9)]
    assert recompressed[0].content != recompressed[1].content
    a = assess_injection(recompressed)
    assert a.signals == [inj.DUPLICATE_PIXELS] and a.outcome is CheckOutcome.INCONCLUSIVE


def test_an_undecodable_frame_is_a_signal_not_a_crash():
    assert assess_injection([_frame(10), CaptureFrame(b"garbage")]).signals == [inj.UNDECODABLE_FRAME]


@pytest.mark.parametrize("times,signals", [
    ((0, 200, 100), [inj.TIMESTAMPS_NOT_INCREASING]),
    ((0, 0, 100), [inj.TIMESTAMPS_NOT_INCREASING]),
    ((0, 3.9, 100), [inj.IMPLAUSIBLE_FRAME_INTERVAL]),
    ((0, 4.0, 100), []),
    ((0, float("nan"), 100), [inj.TIMESTAMPS_INVALID]),
])
def test_implausible_timing(times, signals):
    a = assess_injection([_frame(10 * (i + 1), t) for i, t in enumerate(times)])
    assert a.signals == signals and a.outcome is CheckOutcome.INCONCLUSIVE


@pytest.mark.parametrize("times", [(None, None), (100, None), (5,)])
def test_timing_that_is_not_available_is_said_to_be_unchecked(times):
    a = assess_injection([_frame(10 * (i + 1), t) for i, t in enumerate(times)])
    assert a.signals == [] and "Frame timing was not checked." in a.explanation


def test_frame_content_is_not_logged_or_shown(caplog):
    frame = _frame(10)
    with caplog.at_level(logging.DEBUG):
        assess_injection([frame, frame])
    assert "PNG" not in repr(frame) and "\\x89PNG" not in emitted_text(caplog.records)
