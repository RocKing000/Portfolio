"""
The only way the workflow reads a target repository.

Two rules: a file is readable only if the profile allows it (anything not listed is refused),
and text containing something that looks like a secret is never passed on.
"""
from __future__ import annotations

import re
import subprocess
from pathlib import Path

from .profile import Profile, matches

WRITE, LIMITED, DENIED, IGNORED, UNLISTED = "write", "limited", "denied", "ignored", "unlisted"


class AccessDenied(Exception):
    pass


_SECRETS = {
    "private key": r"-----BEGIN [A-Z ]*PRIVATE KEY-----",
    "Anthropic key": r"sk-ant-[A-Za-z0-9_-]{16,}",
    "API secret key": r"\bsk-[A-Za-z0-9_-]{24,}",
    "GitHub token": r"\bgh[pousr]_[A-Za-z0-9]{30,}",
    "Google key": r"\bAIza[0-9A-Za-z_-]{30,}",
    "AWS access key": r"\bAKIA[0-9A-Z]{16}\b",
    "JSON web token": r"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}",
    "password in a URL": r"\b[a-z+]+://[^/\s:@'\"]+:[^/\s:@'\"$<{]{3,}@",
    "assigned secret": r"(?i)(?:secret|password|passwd|api[_-]?key|token|salt)\w*['\"]?\s*[:=]\s*['\"][A-Za-z0-9+/_=.\-]{16,}['\"]",
}
_SECRET_PATTERNS = {name: re.compile(p) for name, p in _SECRETS.items()}


def find_secrets(text: str) -> list[str]:
    """Names of the secret kinds seen in ``text``. Never returns the matched value."""
    return [name for name, pattern in _SECRET_PATTERNS.items() if pattern.search(text)]


class PathGuard:
    def __init__(self, profile: Profile, revision: str | None = None):
        """``revision`` reads files as they were at that commit; by default, as they are now."""
        self.profile = profile
        self.root = profile.repository.resolve()
        self.revision = revision

    def normalise(self, path: str) -> str:
        """A repository-relative path with forward slashes, or AccessDenied if it escapes."""
        raw = path.replace("\\", "/")
        # ":" would allow drive letters and NTFS streams such as ".env::$DATA".
        if not raw or raw.startswith("/") or ":" in raw:
            raise AccessDenied(f"not a repository-relative path: {path!r}")
        # Windows drops trailing dots and spaces, so ".env." opens ".env".
        if any(part != ".." and part != "." and part.rstrip(". ") != part for part in raw.split("/")):
            raise AccessDenied(f"path segment ends in a dot or space: {path!r}")
        resolved = (self.root / raw).resolve()  # follows links and ".." and expands short names
        if not resolved.is_relative_to(self.root) or resolved == self.root:
            raise AccessDenied(f"outside the repository: {path!r}")
        return resolved.relative_to(self.root).as_posix()

    def access(self, path: str) -> str:
        try:
            relative = self.normalise(path)
        except AccessDenied:
            return DENIED
        p = self.profile
        # The name as asked for is checked too, so a link cannot launder a denied name.
        asked = path.replace("\\", "/")
        if matches(relative, p.deny) or matches(asked, p.deny):
            return DENIED
        if matches(relative, p.ignore):
            return IGNORED
        if matches(relative, p.limited):
            return LIMITED
        if matches(relative, p.write):
            return WRITE
        return UNLISTED

    def may_read(self, path: str) -> bool:
        return self.access(path) in (WRITE, LIMITED)

    def may_write(self, path: str) -> bool:
        return self.access(path) == WRITE

    def read_lines(self, path: str) -> list[str]:
        if not self.may_read(path):
            raise AccessDenied(f"{path}: {self.access(path)}")
        relative = self.normalise(path)
        if self.revision:
            result = self._show(relative)
            if result.returncode:
                raise FileNotFoundError(f"{relative} is not in {self.revision}")
            return result.stdout.decode("utf-8", errors="replace").splitlines()
        file: Path = self.root / relative
        return file.read_text(encoding="utf-8", errors="replace").splitlines()

    def exists(self, path: str) -> bool:
        relative = self.normalise(path)
        if self.revision:
            return self._show(relative).returncode == 0
        return (self.root / relative).is_file()

    def _show(self, relative: str) -> subprocess.CompletedProcess:
        return subprocess.run(
            ["git", "-C", str(self.root), "cat-file", "blob", f"{self.revision}:./{relative}"],
            capture_output=True,
        )
