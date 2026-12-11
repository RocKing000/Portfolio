"""Helpers shared by mock providers (outcome resolution, synthetic identities)."""
from __future__ import annotations

import random
import string
from datetime import date, timedelta

from app.schemas.contracts import ImageQuality, MockScenario, ProcessingStatus

# Clearly synthetic identities. Never real people.
SYNTHETIC_NAMES = ["SAMPLE PERSON", "DEMO APPLICANT", "TEST USER ONE", "MOCK CUSTOMER", "EXAMPLE HOLDER"]
SYNTHETIC_FATHERS = ["SAMPLE PARENT", "DEMO GUARDIAN", "TEST PARENT"]
SYNTHETIC_ADDRESSES = [
    "12 DEMO STREET, SAMPLE NAGAR, TESTCITY 400001",
    "7 MOCK ROAD, EXAMPLE COLONY, DEMOPUR 560001",
]


def resolve_outcome(scenario: MockScenario, quality: ImageQuality | None) -> MockScenario:
    """Map a requested scenario + image quality to the effective mock outcome."""
    if scenario != MockScenario.AUTO:
        return scenario
    if quality is None:
        return MockScenario.SUCCESS
    if "TOO_DARK" in quality.issues or "LOW_CONTRAST" in quality.issues:
        return MockScenario.FAILURE
    if quality.issues:
        return MockScenario.LOW_CONFIDENCE
    return MockScenario.SUCCESS


def status_for(outcome: MockScenario) -> ProcessingStatus:
    return {
        MockScenario.SUCCESS: ProcessingStatus.SUCCESS,
        MockScenario.LOW_CONFIDENCE: ProcessingStatus.LOW_CONFIDENCE,
        MockScenario.FAILURE: ProcessingStatus.FAILED,
        MockScenario.SPOOF: ProcessingStatus.SUCCESS,
    }[outcome]


def confidence(rng: random.Random, outcome: MockScenario) -> float:
    if outcome == MockScenario.FAILURE:
        return round(rng.uniform(0.10, 0.40), 3)
    if outcome == MockScenario.LOW_CONFIDENCE:
        return round(rng.uniform(0.50, 0.68), 3)
    return round(rng.uniform(0.90, 0.99), 3)


def synthetic_dob(rng: random.Random) -> str:
    start = date(1965, 1, 1)
    return (start + timedelta(days=rng.randint(0, 365 * 38))).isoformat()


def letters(rng: random.Random, n: int) -> str:
    return "".join(rng.choice(string.ascii_uppercase) for _ in range(n))


def digits(rng: random.Random, n: int) -> str:
    return "".join(rng.choice(string.digits) for _ in range(n))
