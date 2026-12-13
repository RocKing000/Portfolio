"""The "no answer" statuses of the service contract (decision D7)."""
import pytest

from app.schemas.contracts import FraudDetectionResponse, ProcessingStatus


def response(status, is_mock):
    return FraudDetectionResponse(status=status, is_mock=is_mock, provider="none", risk_score=0.0, risk_level="UNKNOWN")


@pytest.mark.parametrize("status", [ProcessingStatus.UNAVAILABLE, ProcessingStatus.UNSUPPORTED])
@pytest.mark.parametrize("is_mock", [False, True])
def test_no_answer_is_never_rewritten(status, is_mock):
    body = response(status, is_mock).model_dump(by_alias=True, mode="json")
    assert (body["status"], body["isMock"]) == (status.value, is_mock)


@pytest.mark.parametrize("status", [ProcessingStatus.SUCCESS, ProcessingStatus.LOW_CONFIDENCE, ProcessingStatus.FAILED])
def test_a_mock_outcome_is_still_simulated(status):
    assert response(status, True).status == ProcessingStatus.SIMULATED
