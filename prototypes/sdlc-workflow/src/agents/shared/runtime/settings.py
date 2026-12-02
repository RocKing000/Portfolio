"""Model settings, from SDLC_* environment variables or the same lines in a .env file."""
from __future__ import annotations

import os
from dataclasses import dataclass, field
from pathlib import Path

PROVIDERS = ("fake", "anthropic", "openai", "openai-compatible")


@dataclass(frozen=True)
class Settings:
    provider: str = "fake"
    model: str = ""
    api_key: str = field(default="", repr=False)  # never shown in errors or logs
    base_url: str = ""
    max_tokens_per_item: int = 300_000
    price_input: float | None = None  # US dollars per million tokens
    price_output: float | None = None
    thinking: str = "adaptive"


def _read_env_file(path: Path) -> dict[str, str]:
    """Only SDLC_* lines are taken; other settings in the file are none of our business."""
    values: dict[str, str] = {}
    if not path.is_file():
        return values
    for line in path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        key, separator, value = line.strip().removeprefix("export ").partition("=")
        key, value = key.strip(), value.strip()
        if not separator or not key.startswith("SDLC_"):
            continue
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
            value = value[1:-1]
        values[key] = value
    return values


def load_settings(home: Path, environ: dict[str, str] | None = None) -> Settings:
    environ = dict(os.environ) if environ is None else environ
    values = _read_env_file(home / ".env")
    values.update({k: v for k, v in environ.items() if k.startswith("SDLC_") and v})

    def get(name: str, default: str = "") -> str:
        return values.get(f"SDLC_{name}", "").strip() or default

    def number(name: str, kind, default=None):
        text = get(name)
        if not text:
            return default
        try:
            return kind(text)
        except ValueError:
            raise ValueError(f"SDLC_{name} must be a number, not {text!r}") from None

    settings = Settings(
        provider=get("MODEL_PROVIDER", "fake").lower(),
        model=get("MODEL"),
        api_key=get("API_KEY"),
        base_url=get("BASE_URL"),
        max_tokens_per_item=number("MAX_TOKENS_PER_ITEM", int, 300_000),
        price_input=number("PRICE_INPUT_PER_MTOK", float),
        price_output=number("PRICE_OUTPUT_PER_MTOK", float),
        thinking=get("THINKING", "adaptive").lower(),
    )
    if settings.provider not in PROVIDERS:
        raise ValueError(f"SDLC_MODEL_PROVIDER must be one of: {', '.join(PROVIDERS)}")
    if settings.provider != "fake":
        missing = [n for n, v in (("SDLC_MODEL", settings.model), ("SDLC_API_KEY", settings.api_key)) if not v]
        if settings.provider == "openai-compatible":
            # A local server may need no key, but it does need an address.
            missing = [m for m in missing if m != "SDLC_API_KEY"]
            if not settings.base_url:
                missing.append("SDLC_BASE_URL")
        if missing:
            raise ValueError(f"{settings.provider} needs: {', '.join(missing)} (see .env.example)")
    return settings
