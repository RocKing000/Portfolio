"""
Select the little a task needs from a repository, in two steps:

1. ``candidates`` ranks file names by how well they match the request.
2. ``excerpts`` takes the matching lines, with some surroundings, from the chosen files,
   within a fixed budget.

A model is never given the whole source tree, and every excerpt handed over is recorded.
"""
from __future__ import annotations

import math
import re
import subprocess
from dataclasses import asdict, dataclass

from .guard import PathGuard, find_secrets
from .profile import matches

_STOPWORDS = frozenset(
    "a an and are as at be by can for from has have in into is it its make need needs not of on or "
    "should so that the their then there this to we when where which will with add change update "
    "fix new page pages please want would show feat chore build refactor perf test".split()
)
HEAD_LINES = 40  # shown from a chosen file that contains none of the terms


@dataclass(frozen=True)
class Excerpt:
    path: str
    start: int  # 1-based, inclusive
    end: int
    text: str

    def record(self) -> dict:
        data = asdict(self)
        data["characters"] = len(data.pop("text"))
        return data


@dataclass
class Selection:
    excerpts: list[Excerpt]
    withheld: list[dict]  # excerpts dropped because they looked like they held a secret


@dataclass(frozen=True)
class Candidate:
    path: str
    terms: tuple[str, ...]
    score: float


def _stem(word: str) -> str:
    """Searching is by substring, so a shorter stem also finds plurals and verb forms."""
    for ending in ("ing", "ed", "es", "s"):
        if word.endswith(ending) and len(word) - len(ending) >= 4:
            return word[: -len(ending)]
    return word


def search_terms(request: str, limit: int = 10) -> list[str]:
    words = re.findall(r"[A-Za-z][A-Za-z0-9_]{2,}", request)
    unique = dict.fromkeys(_stem(w.lower()) for w in words if w.lower() not in _STOPWORDS)
    return sorted(unique, key=len, reverse=True)[:limit]


def _git(guard: PathGuard, *args: str) -> subprocess.CompletedProcess:
    result = subprocess.run(
        ["git", "-C", str(guard.root), *args],
        capture_output=True, text=True, encoding="utf-8", errors="replace",
    )
    if result.returncode > 1:
        raise RuntimeError(f"git failed in {guard.root}: {result.stderr.strip()}")
    return result


def _pathspecs(guard: PathGuard) -> list[str]:
    # Do not even search ignored folders; they are large. The guard still filters the result.
    return ["--", ".", *(f":(exclude,icase,glob){p}" for p in guard.profile.ignore)]


def _files_containing(guard: PathGuard, term: str) -> list[str]:
    """Tracked files containing ``term``. Only names come back; the guard filters them."""
    revision = [guard.revision] if guard.revision else []
    out = _git(guard, "grep", "-l", "-I", "-i", "-F", "-z", "-e", term, *revision, *_pathspecs(guard)).stdout
    names = [n.split(":", 1)[1] if guard.revision else n for n in out.split("\0") if n]
    return [n for n in names if guard.may_read(n)]


def _tracked_files(guard: PathGuard) -> list[str]:
    if guard.revision:
        # ls-tree takes no exclusion patterns; the guard drops ignored files afterwards.
        out = _git(guard, "ls-tree", "-r", "--name-only", "-z", guard.revision).stdout
    else:
        out = _git(guard, "ls-files", "-z", *_pathspecs(guard)).stdout
    return [n for n in out.split("\0") if n]


def candidates(guard: PathGuard, request: str, limit: int = 60) -> list[Candidate]:
    """
    Files that mention the request's words, best first. A word found in few files counts for
    more than a common one, a word in the file name counts double, and files the profile ranks
    lower (indexes, documentation) are pushed down.
    """
    tracked = [n for n in _tracked_files(guard) if guard.may_read(n)]
    plain = {n: n.lower().replace("-", "").replace("_", "") for n in tracked}
    hits: dict[str, list[str]] = {}
    for term in search_terms(request):
        named = [n for n in tracked if term in plain[n]]
        hits[term] = sorted({*_files_containing(guard, term), *named})
    total = len({path for paths in hits.values() for path in paths}) or 1
    scores: dict[str, float] = {}
    found: dict[str, list[str]] = {}
    for term, paths in hits.items():
        weight = math.log(1 + total / len(paths)) if paths else 0
        for path in paths:
            in_name = term in plain.get(path, "")
            scores[path] = scores.get(path, 0) + weight * (3 if in_name else 1)
            found.setdefault(path, []).append(term)
    for path in scores:
        if matches(path, guard.profile.rank_lower):
            scores[path] *= 0.3
    ranked = sorted(scores, key=lambda p: (-scores[p], len(p), p))[:limit]
    return [Candidate(p, tuple(found[p]), round(scores[p], 2)) for p in ranked]


def excerpts(guard: PathGuard, files: list[str], terms: list[str]) -> Selection:
    budget = guard.profile.budget
    around = budget["lines_around"]
    taken_excerpts: list[Excerpt] = []
    withheld: list[dict] = []
    used = 0
    chosen = [f for f in dict.fromkeys(files) if guard.may_read(f) and guard.exists(f)][: budget["max_files"]]
    # Every chosen file gets a share, so the first cannot use up the whole budget.
    share = budget["max_characters"] // max(len(chosen), 1)
    for path in chosen:
        lines = guard.read_lines(path)
        found = [i for i, line in enumerate(lines) if any(t.lower() in line.lower() for t in terms)]
        ranges: list[list[int]] = []
        for i in found:
            lo, hi = max(0, i - around), min(len(lines), i + around + 1)
            if ranges and lo <= ranges[-1][1]:
                ranges[-1][1] = hi
            else:
                ranges.append([lo, hi])
        if not ranges and lines:
            ranges = [[0, min(len(lines), HEAD_LINES)]]
        taken, characters = 0, 0
        for lo, hi in ranges:
            hi = min(hi, lo + budget["max_lines_per_file"] - taken)
            if hi <= lo:
                break
            text = "\n".join(lines[lo:hi])[:share]  # also caps very long single lines
            if characters + len(text) > share or used + len(text) > budget["max_characters"]:
                break
            kinds = find_secrets("\n".join(lines[lo:hi]))
            if kinds:
                withheld.append({"path": path, "start": lo + 1, "end": hi, "reason": kinds})
                continue
            taken_excerpts.append(Excerpt(path, lo + 1, hi, text))
            used += len(text)
            characters += len(text)
            taken += hi - lo
    return Selection(taken_excerpts, withheld)
