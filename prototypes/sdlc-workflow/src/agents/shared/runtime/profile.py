"""A project profile: everything the workflow knows about one target repository."""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from functools import lru_cache
from pathlib import Path

import yaml


@lru_cache(maxsize=None)
def _glob(pattern: str) -> re.Pattern[str]:
    """
    Translate a repository path pattern. ``*`` stays inside one folder, ``**`` crosses folders.

    Matching ignores case because Windows does: ``Data/Private/x`` is the same file as
    ``data/private/x``.
    """
    out, i = [], 0
    while i < len(pattern):
        if pattern.startswith("**/", i):
            out.append("(?:.*/)?")
            i += 3
        elif pattern.startswith("**", i):
            out.append(".*")
            i += 2
        elif pattern[i] == "*":
            out.append("[^/]*")
            i += 1
        elif pattern[i] == "?":
            out.append("[^/]")
            i += 1
        else:
            out.append(re.escape(pattern[i]))
            i += 1
    return re.compile("".join(out) + r"\Z", re.IGNORECASE)


def matches(path: str, patterns: list[str]) -> bool:
    return any(_glob(p).match(path) for p in patterns)


@dataclass(frozen=True)
class RiskClass:
    name: str
    rank: int
    paths: list[str] = field(default_factory=list)
    checks: list[str] = field(default_factory=list)
    needs_acknowledgement: bool = False


@dataclass(frozen=True)
class Profile:
    name: str
    repository: Path
    deny: list[str]
    ignore: list[str]
    write: list[str]
    limited: list[str]
    classes: dict[str, RiskClass]
    default_class: str
    budget: dict[str, int]
    context_notes: str = ""
    rank_lower: list[str] = field(default_factory=list)

    def classify(self, paths: list[str]) -> list[RiskClass]:
        """Every risk class that applies to these files, highest risk first."""
        hit = [c for c in self.classes.values() if any(matches(p, c.paths) for p in paths)]
        return sorted(hit or [self.classes[self.default_class]], key=lambda c: -c.rank)


def default_project(projects: Path, chosen: str = "") -> str:
    """The named project, else the one in projects/DEFAULT, else the only one there is."""
    if chosen:
        return chosen
    marker = projects / "DEFAULT"
    if marker.is_file():
        return marker.read_text(encoding="utf-8").strip()
    found = [p.name for p in projects.glob("*") if (p / "profile.yaml").is_file()]
    if len(found) != 1:
        raise ValueError("say which project with --project")
    return found[0]


def load_profile(folder: Path, repository: Path | None = None) -> Profile:
    def read(name: str) -> dict:
        return yaml.safe_load((folder / name).read_text(encoding="utf-8")) or {}

    main, paths, classes = read("profile.yaml"), read("paths.yaml"), read("classes.yaml")
    notes = folder / "context.md"
    # A relative path in a profile starts from the folder that holds "projects".
    configured = folder.resolve().parents[1] / main["repository"]
    return Profile(
        name=main["name"],
        repository=Path(repository) if repository else configured,
        deny=paths["deny"],
        ignore=paths.get("ignore", []),
        write=paths.get("write", []),
        limited=paths.get("limited", []),
        rank_lower=paths.get("rank_lower", []),
        classes={n: RiskClass(name=n, **v) for n, v in classes["classes"].items()},
        default_class=classes["default"],
        budget=main["context_budget"],
        context_notes=notes.read_text(encoding="utf-8") if notes.exists() else "",
    )
