"""What each stage must produce. A reply that does not fit is an error, not a partial result."""
from __future__ import annotations

from typing import Literal

from pydantic import BaseModel, ConfigDict, Field


class _Strict(BaseModel):
    model_config = ConfigDict(extra="forbid")


class Discovery(_Strict):
    files: list[str] = Field(min_length=1)
    search_terms: list[str] = []


class Requirement(_Strict):
    id: str
    text: str
    acceptance: list[str] = Field(min_length=1)


class Requirements(_Strict):
    summary: str
    requirements: list[Requirement] = Field(min_length=1)
    questions: list[str] = []


class PlannedFile(_Strict):
    path: str
    change: str


class Design(_Strict):
    approach: str
    files: list[PlannedFile] = Field(min_length=1)
    risks: list[str] = []
    test_plan: list[str] = Field(min_length=1)
    rollback: str


class DesignReview(_Strict):
    concerns: list[str] = []


class Changes(_Strict):
    summary: str
    files: list[str] = Field(min_length=1)


class Check(_Strict):
    name: str
    outcome: Literal["passed", "failed", "not_run"]
    detail: str = ""


class TestReport(_Strict):
    summary: str
    checks: list[Check]
    unresolved: list[str] = []
