"""One folder per work item: artefacts, approvals, costs and a record of what the model saw."""
from __future__ import annotations

import json
import re
from datetime import datetime, timezone
from pathlib import Path

_ID = re.compile(r"[a-z0-9][a-z0-9-]{0,80}\Z")


class RunStore:
    def __init__(self, root: Path, run_id: str):
        if not _ID.match(run_id):
            raise ValueError(f"invalid work item id: {run_id!r}")
        self.id = run_id
        self.folder = root / run_id

    @classmethod
    def create(cls, root: Path, request: str) -> "RunStore":
        slug = "-".join(re.findall(r"[a-z0-9]+", request.lower())[:5])[:40] or "work-item"
        stamp = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S")
        for n in range(1, 100):
            run_id = f"{stamp}-{slug}" + (f"-{n}" if n > 1 else "")
            try:
                (root / run_id).mkdir(parents=True)
            except FileExistsError:
                continue
            return cls(root, run_id)
        raise RuntimeError("could not create a run folder")

    @property
    def checkpoint(self) -> Path:
        return self.folder / "checkpoint.sqlite"

    def write_json(self, name: str, data: dict) -> None:
        (self.folder / name).write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")

    def read_json(self, name: str) -> dict:
        return json.loads((self.folder / name).read_text(encoding="utf-8"))

    def write_text(self, name: str, text: str) -> None:
        (self.folder / name).write_text(text, encoding="utf-8")

    def append(self, log: str, entry: dict) -> None:
        stamped = {"at": datetime.now(timezone.utc).isoformat(timespec="seconds"), **entry}
        with (self.folder / f"{log}.jsonl").open("a", encoding="utf-8") as handle:
            handle.write(json.dumps(stamped) + "\n")

    def read_log(self, log: str) -> list[dict]:
        path = self.folder / f"{log}.jsonl"
        if not path.exists():
            return []
        return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line]
