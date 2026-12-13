"""PAD provider boundary. The "provider" here is a test double with a throwaway file: it detects nothing."""
import hashlib

import numpy as np
import pytest

from app.schemas.programme_contracts import CheckOutcome
from modules.liveness import pad

CROP = np.zeros((32, 32, 3), dtype=np.uint8)


@pytest.fixture(autouse=True)
def _not_synthetic(monkeypatch):
    monkeypatch.delenv("EKYC_SYNTHETIC_TEST_MODE", raising=False)


class Double:
    def __init__(self, path, score=0.9, **spec):
        path.write_bytes(b"not a model")
        self.model_path = path
        values = dict(provider="test-double", model="m", version="1", licence="test only",
                      model_sha256=hashlib.sha256(b"not a model").hexdigest(), threshold=0.5)
        self.spec = pad.PadProviderSpec(**{**values, **spec})
        self.score, self.calls = score, 0

    def bona_fide_score(self, face_bgr):
        self.calls += 1
        if isinstance(self.score, Exception):
            raise self.score
        return self.score


def _approve(monkeypatch, provider):
    monkeypatch.setattr(pad, "APPROVED_PAD_PROVIDERS", frozenset({provider.spec}))
    monkeypatch.setattr(pad, "APPROVED_PAD_SHA256", frozenset({provider.spec.model_sha256}))


def test_nothing_is_approved():
    assert pad.APPROVED_PAD_PROVIDERS == frozenset() and pad.APPROVED_PAD_SHA256 == frozenset()


def test_without_a_provider_pad_is_unavailable():
    a = pad.assess_pad(CROP)
    assert a.outcome is CheckOutcome.UNAVAILABLE and a.score is None and not a.provider_ref.simulated
    assert a.explanation.startswith("NO_APPROVED_PAD_PROVIDER")


def test_an_unapproved_provider_is_never_run(tmp_path):
    double = Double(tmp_path / "m")
    a = pad.assess_pad(CROP, double)
    assert a.outcome is CheckOutcome.UNAVAILABLE and a.explanation.startswith("PAD_PROVIDER_NOT_APPROVED") and double.calls == 0


@pytest.mark.parametrize("missing", ["APPROVED_PAD_PROVIDERS", "APPROVED_PAD_SHA256"])
def test_both_allow_lists_are_needed(tmp_path, monkeypatch, missing):
    double = Double(tmp_path / "m")
    _approve(monkeypatch, double)
    monkeypatch.setattr(pad, missing, frozenset())
    assert pad.assess_pad(CROP, double).outcome is CheckOutcome.UNAVAILABLE and double.calls == 0


@pytest.mark.parametrize("spec,reason", [
    (dict(licence=" "), "PAD_PROVIDER_METADATA_INCOMPLETE"),
    (dict(threshold=float("nan")), "PAD_THRESHOLD_INVALID"),
    (dict(threshold=1.5), "PAD_THRESHOLD_INVALID"),
])
def test_an_incomplete_approval_is_unavailable(tmp_path, monkeypatch, spec, reason):
    double = Double(tmp_path / "m", **spec)
    _approve(monkeypatch, double)
    assert pad.assess_pad(CROP, double).explanation.startswith(reason) and double.calls == 0


def test_a_changed_or_missing_model_file_is_unavailable(tmp_path, monkeypatch):
    double = Double(tmp_path / "m")
    _approve(monkeypatch, double)
    double.model_path.write_bytes(b"swapped")
    assert pad.assess_pad(CROP, double).explanation.startswith("PAD_MODEL_HASH_MISMATCH")
    double.model_path.unlink()
    assert pad.assess_pad(CROP, double).explanation.startswith("PAD_MODEL_MISSING")
    assert double.calls == 0


@pytest.mark.parametrize("score,outcome", [(0.5, CheckOutcome.PASSED), (0.49, CheckOutcome.FAILED)])
def test_the_approved_threshold_decides(tmp_path, monkeypatch, score, outcome):
    double = Double(tmp_path / "m", score=score)
    _approve(monkeypatch, double)
    a = pad.assess_pad(CROP, double)
    assert a.outcome is outcome and a.score == score
    ref = a.provider_ref
    assert (ref.provider, ref.model, ref.version, ref.threshold, ref.simulated) == ("test-double", "m", "1", 0.5, False)


@pytest.mark.parametrize("score", [float("nan"), -0.1, 1.1, RuntimeError("secret detail")])
def test_a_provider_failure_is_inconclusive(tmp_path, monkeypatch, score):
    double = Double(tmp_path / "m", score=score)
    _approve(monkeypatch, double)
    a = pad.assess_pad(CROP, double)
    assert a.outcome is CheckOutcome.INCONCLUSIVE and a.score is None and "secret" not in a.explanation


def test_no_face_crop_is_inconclusive(tmp_path, monkeypatch):
    double = Double(tmp_path / "m")
    _approve(monkeypatch, double)
    for crop in (None, np.zeros((0, 0, 3), dtype=np.uint8)):
        assert pad.assess_pad(crop, double).outcome is CheckOutcome.INCONCLUSIVE
    assert double.calls == 0


@pytest.mark.parametrize("value", [None, "", "false", "1", "yes"])
def test_the_simulated_adapter_does_not_exist_outside_synthetic_test_mode(monkeypatch, value):
    if value is not None:
        monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", value)
    with pytest.raises(RuntimeError):
        pad.SimulatedPadAdapter()
    assert pad.assess_pad(CROP).outcome is CheckOutcome.UNAVAILABLE


def test_synthetic_test_mode_answers_simulated_without_a_score(monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")
    adapter = pad.SimulatedPadAdapter()
    for a in (pad.assess_pad(CROP), pad.assess_pad(CROP, adapter)):
        assert a.outcome is CheckOutcome.SIMULATED and a.score is None and a.provider_ref.simulated
        assert a.explanation.startswith("SIMULATED")
    # An adapter kept from a test environment is refused once the mode is off.
    monkeypatch.delenv("EKYC_SYNTHETIC_TEST_MODE")
    assert pad.assess_pad(CROP, adapter).outcome is CheckOutcome.UNAVAILABLE


def test_synthetic_test_mode_does_not_give_liveness_a_pad_model(monkeypatch):
    monkeypatch.setenv("EKYC_SYNTHETIC_TEST_MODE", "true")
    model, status = pad.get_pad()
    assert model is None and status.available is False and status.reason == "PAD_MODEL_NOT_INSTALLED"
