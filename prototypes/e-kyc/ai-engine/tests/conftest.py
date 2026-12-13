"""Test configuration. The API contract tests run the service with the mock OCR engine; tests that exercise the
real engine build their own OcrService (see test_ocr_engine.py) so they never depend on process-wide settings."""
import os

import pytest

os.environ.setdefault("EKYC_AI_SIMULATED_LATENCY_MS", "0")
os.environ.setdefault("EKYC_OCR_ENGINE", "mock")
# Decision D7: mock providers exist only in a synthetic test environment, which this is.
os.environ["EKYC_SYNTHETIC_TEST_MODE"] = "true"
# Decision D11: the contract tests call the service without a key, whatever the developer's environment holds.
# test_ws9_service_auth.py covers the authenticated and unconfigured states.
os.environ["EKYC_SERVICE_KEY"] = ""
os.environ["EKYC_ALLOW_UNAUTHENTICATED"] = "true"


@pytest.fixture(autouse=True)
def _fresh_providers():
    """Providers are chosen once per process from the environment; a test that changes it must not leak into the next."""
    from modules.registry import get_providers
    get_providers.cache_clear()
    yield
    get_providers.cache_clear()
