import os

import pytest


@pytest.fixture(autouse=True)
def no_real_model(monkeypatch):
    """Model settings in the developer's own shell must never reach a test."""
    for name in [n for n in os.environ if n.startswith("SDLC_")]:
        monkeypatch.delenv(name)
