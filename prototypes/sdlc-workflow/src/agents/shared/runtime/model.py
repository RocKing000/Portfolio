"""
The model interface, and a fake model that costs nothing and sends nothing anywhere.

A real provider is added behind the same interface in a later phase.
"""
from __future__ import annotations

import json
from dataclasses import dataclass
from typing import Protocol


@dataclass(frozen=True)
class ModelReply:
    text: str
    model: str
    input_tokens: int = 0
    output_tokens: int = 0
    cost_usd: float | None = 0.0  # None when no prices are configured


class Model(Protocol):
    def complete(self, agent: str, task: dict) -> ModelReply:
        """``task`` holds everything the agent may see; nothing else is passed."""


class FakeModel:
    """Predictable placeholder replies. Its output is not a real analysis of anything."""

    name = "fake"

    def complete(self, agent: str, task: dict) -> ModelReply:
        request = task["request"]
        feedback = task.get("feedback", [])
        seen = list(dict.fromkeys(e["path"] for e in task.get("excerpts", [])))
        revision = f" (revised after: {feedback[-1]})" if feedback else ""
        approved = [f["path"] for f in task.get("design", {}).get("files", [])]

        body = {
            "discovery": lambda: {"files": [c["path"] for c in task["candidates"][: task["most_files"]]]},
            "requirements": lambda: {
                "summary": f"[FAKE] {request}{revision}",
                "requirements": [{"id": "R1", "text": request, "acceptance": ["[FAKE] The change is visible."]}],
                "questions": ["[FAKE] Which pages are affected?"],
            },
            "design": lambda: {
                "approach": f"[FAKE] Smallest change for: {request}{revision}",
                "files": [{"path": p, "change": "[FAKE] edit"} for p in (seen[:2] or ["src/App.jsx"])],
                "risks": [],
                "test_plan": ["[FAKE] Run the checks for this change class."],
                "rollback": "[FAKE] Revert the branch.",
            },
            "design_review": lambda: {"concerns": []},
            "developer": lambda: {"summary": f"[FAKE] No file was changed.{revision}", "files": approved},
            "tester": lambda: {
                "summary": f"[FAKE] No check was run.{revision}",
                "checks": [{"name": c, "outcome": "not_run", "detail": "fake model"} for c in task.get("checks", [])],
                "unresolved": [],
            },
        }[agent]()

        # Fenced like real replies often are, so the parser is exercised on every run.
        text = f"```json\n{json.dumps(body, indent=2)}\n```"
        return ModelReply(text, self.name, input_tokens=len(json.dumps(task)) // 4, output_tokens=len(text) // 4)
