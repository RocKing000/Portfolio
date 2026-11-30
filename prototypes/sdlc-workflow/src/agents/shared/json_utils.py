"""Parse JSON out of a model reply, which is often wrapped in a code fence or in prose."""
from __future__ import annotations

import json
import re
from typing import Any

_FENCE = re.compile(r"```(?:json)?\s*\n(.*?)```", re.DOTALL | re.IGNORECASE)


def parse_llm_json(text: str) -> Any:
    """
    Return the first JSON object or array found in ``text``.

    Raises json.JSONDecodeError when there is none, so callers that already handle
    json.loads failures keep working.
    """
    stripped = (text or "").strip()
    candidates = [stripped] + [m.strip() for m in _FENCE.findall(stripped)]
    for candidate in candidates:
        try:
            return json.loads(candidate)
        except json.JSONDecodeError:
            pass

    decoder = json.JSONDecoder()
    for match in re.finditer(r"[{\[]", stripped):
        try:
            value, _ = decoder.raw_decode(stripped, match.start())
            return value
        except json.JSONDecodeError:
            continue
    raise json.JSONDecodeError("no JSON object found in model reply", stripped, 0)


def parse_llm_json_or(text: str, default: Any) -> Any:
    """Like parse_llm_json, but return ``default`` if there is no JSON of that kind."""
    try:
        value = parse_llm_json(text)
    except json.JSONDecodeError:
        return default
    return value if isinstance(value, type(default)) else default
