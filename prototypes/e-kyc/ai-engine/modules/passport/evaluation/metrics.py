"""Metric calculations.  Pure functions, no I/O.  Nothing here defines a confidence threshold."""
from __future__ import annotations

import math
from typing import Iterable, Optional, Sequence


def wilson(k: int, n: int, z: float = 1.96) -> Optional[tuple[float, float]]:
    """Wilson score interval for a proportion (95% by default).  None when n == 0."""
    if n <= 0:
        return None
    p = k / n
    d = 1 + z * z / n
    centre = (p + z * z / (2 * n)) / d
    half = z * math.sqrt(p * (1 - p) / n + z * z / (4 * n * n)) / d
    return (max(0.0, centre - half), min(1.0, centre + half))


def rate(k: int, n: int) -> dict:
    ci = wilson(k, n)
    return {"k": k, "n": n, "rate": (k / n) if n else None, "ci95": [round(ci[0], 4), round(ci[1], 4)] if ci else None}


def levenshtein(a: str, b: str) -> int:
    if a == b:
        return 0
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb)))
        prev = cur
    return prev[-1]


def cer(pairs: Iterable[tuple[str, str]]) -> dict:
    """Character error rate over (reference, hypothesis) pairs: total edits / total reference characters."""
    edits = chars = n = 0
    for ref, hyp in pairs:
        edits += levenshtein(ref, hyp)
        chars += len(ref)
        n += 1
    return {"n": n, "reference_chars": chars, "edits": edits, "cer": (edits / chars) if chars else None}


def precision_recall(tp: int, fp: int, fn: int) -> dict:
    return {"tp": tp, "fp": fp, "fn": fn,
            "precision": rate(tp, tp + fp), "recall": rate(tp, tp + fn)}


def distribution(values: Sequence[float]) -> dict:
    """Plain summary of raw scores.  These are engine scores, not probabilities of correctness."""
    v = sorted(values)
    n = len(v)
    if not n:
        return {"n": 0}
    q = lambda f: v[min(n - 1, int(f * (n - 1) + 0.5))]  # noqa: E731
    return {"n": n, "min": round(v[0], 4), "p25": round(q(0.25), 4), "median": round(q(0.5), 4), "p75": round(q(0.75), 4), "max": round(v[-1], 4),
            "mean": round(sum(v) / n, 4)}


def brier(probs: Sequence[float], outcomes: Sequence[int]) -> float:
    return sum((p - o) ** 2 for p, o in zip(probs, outcomes)) / len(probs)


def ece(probs: Sequence[float], outcomes: Sequence[int], bins: int = 10) -> float:
    n = len(probs)
    total = 0.0
    for b in range(bins):
        lo, hi = b / bins, (b + 1) / bins
        idx = [i for i, p in enumerate(probs) if (lo <= p < hi) or (b == bins - 1 and p == 1.0)]
        if idx:
            conf = sum(probs[i] for i in idx) / len(idx)
            acc = sum(outcomes[i] for i in idx) / len(idx)
            total += len(idx) / n * abs(conf - acc)
    return total


def calibration_gate(*, probabilities: Sequence[float], outcomes: Sequence[int], independent_ground_truth: bool, evidence_tier: str,
                     min_samples: Optional[int]) -> dict:
    """Brier score and ECE are reported only when the caller states, explicitly, that independently labelled ground truth exists
    for real documents of the evidence tier AND supplies the minimum sample size it can justify.  No default exists on purpose:
    the harness refuses to choose a number."""
    base = {"evidenceTier": evidence_tier, "n": len(probabilities)}
    if not probabilities:
        return {**base, "status": "NOT_COMPUTED", "reason": "no calibrated probabilities exist (the passport components emit none)"}
    if evidence_tier != "VERIFIED_INDIAN_LAYOUT" or not independent_ground_truth:
        return {**base, "status": "NOT_COMPUTED", "reason": "no independent ground truth on verified real documents"}
    if min_samples is None or len(probabilities) < min_samples:
        return {**base, "status": "NOT_COMPUTED", "reason": "sample size below the caller-justified minimum (or none given)"}
    return {**base, "status": "COMPUTED", "brier": round(brier(probabilities, outcomes), 6), "ece": round(ece(probabilities, outcomes), 6)}
