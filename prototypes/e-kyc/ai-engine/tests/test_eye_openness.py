"""EXPERIMENTAL eye-openness heuristic, on cartoon faces only. This shows the plumbing separates drawn open eyes from drawn
closed ones; it is not evidence about real eyes."""
import numpy as np
import pytest

from tests.fixtures.synthetic_faces import draw_face
from modules.liveness.engine import eye_openness, get_engine

pytestmark = pytest.mark.skipif(not get_engine().readiness()["ready"], reason="YuNet model not installed")


@pytest.mark.parametrize("scale", [0.75, 0.8, 0.85, 0.9])
@pytest.mark.parametrize("brightness", [-12, 0, 10])
def test_drawn_closed_eyes_measure_far_below_open_eyes(scale, brightness):
    opened = get_engine().analyse(draw_face(scale=scale, brightness=brightness))
    closed = get_engine().analyse(draw_face(scale=scale, brightness=brightness, eyes_closed=True))
    assert opened.face_count == closed.face_count == 1
    assert closed.eye_openness < 0.55 * opened.eye_openness


def test_a_turned_head_is_not_measured():
    assert get_engine().analyse(draw_face(scale=0.85, yaw=0.8)).eye_openness is None
    assert get_engine().analyse(draw_face(scale=0.85, yaw=-1.2)).eye_openness is None


def test_uncertain_input_gives_no_value_instead_of_a_guess():
    flat = np.full((300, 300), 180, np.uint8)
    assert eye_openness(flat, (100, 120), (200, 120), 100) is None          # no contrast
    assert eye_openness(flat, (10, 5), (110, 5), 100) is None               # box outside the picture
    assert eye_openness(flat, (100, 120), (120, 120), 20) is None           # eyes too small
    one_eye = flat.copy()
    one_eye[110:130, 90:110] = 20
    assert eye_openness(one_eye, (100, 120), (200, 120), 100) is None       # only one eye visible
