"""Collect what a log record would actually emit: the message plus non-standard (extra) attributes."""
import logging

_STANDARD = set(vars(logging.LogRecord("x", 0, "x", 0, "x", None, None))) | {"message", "asctime"}


def emitted_text(records) -> str:
    parts = []
    for r in records:
        parts.append(r.getMessage())
        parts.extend(f"{k}={v}" for k, v in vars(r).items() if k not in _STANDARD)
        if r.exc_info:
            parts.append(logging.Formatter().formatException(r.exc_info))
    return " ".join(parts)
