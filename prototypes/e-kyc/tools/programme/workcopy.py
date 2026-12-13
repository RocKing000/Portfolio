"""Isolated per-workstream copies of the working tree, and three-way merge back. Nothing is committed.

    python tools/programme/workcopy.py create ws3 [--datasets] [--node-modules]
    python tools/programme/workcopy.py diff ws3            list what the workstream changed
    python tools/programme/workcopy.py merge ws3           merge it into the working tree; reports conflicts

A copy holds source and documents only: no storage, keys, snapshots, build output or virtual environment.
"""
from __future__ import annotations

import os
import shutil
import stat
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORK = ROOT / ".work"

SKIP_ANYWHERE = {"node_modules", ".venv", "bin", "obj", ".angular", "dist", "__pycache__", ".pytest_cache", ".state",
                 "TestResults", "coverage", "out-tsc", ".git", ".vs"}
SKIP_TOP = {".local", "storage", "baselines", ".work", "Reference Code"}
SKIP_PATHS = {"tests/system/artifacts", "tests/hardware/results"}
SKIP_SUFFIXES = {".mdf", ".ldf", ".bak", ".key", ".pfx", ".pem"}
DATASETS = "ai-engine/datasets"


def is_link(path: Path) -> bool:
    """A symbolic link or a Windows junction. Never followed: a copy must not reach outside the tree."""
    info = os.lstat(path)
    return path.is_symlink() or bool(getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def files(base: Path, datasets: bool):
    for folder, names, filenames in os.walk(base):
        relative = Path(folder).relative_to(base)
        keep = []
        for name in names:
            path = (relative / name).as_posix()
            if name in SKIP_ANYWHERE or path in SKIP_PATHS or (relative == Path(".") and name in SKIP_TOP):
                continue
            if path == DATASETS and not datasets:
                continue
            if is_link(Path(folder) / name):
                continue
            keep.append(name)
        names[:] = keep
        for name in filenames:
            if Path(name).suffix.lower() not in SKIP_SUFFIXES and name != ".env":
                yield (relative / name).as_posix()


def create(ws: str, datasets: bool, node_modules: bool) -> None:
    target = WORK / ws
    if target.exists():
        sys.exit(f"{target} already exists")
    listed = list(files(ROOT, datasets))
    for copy in ("base", "tree"):
        for name in listed:
            destination = target / copy / name
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ROOT / name, destination)
    if node_modules:
        link = target / "tree" / "frontend" / "angular-app" / "node_modules"
        subprocess.run(["cmd", "/c", "mklink", "/J", str(link), str(ROOT / "frontend" / "angular-app" / "node_modules")], check=True)
    print(f"{ws}: {len(listed)} files -> {target / 'tree'}")


def changes(ws: str):
    base, tree = WORK / ws / "base", WORK / ws / "tree"
    before, after = set(files(base, True)), set(files(tree, True))
    added = sorted(after - before)
    removed = sorted(before - after)
    modified = sorted(n for n in before & after if (base / n).read_bytes() != (tree / n).read_bytes())
    return added, modified, removed


def merge(ws: str) -> int:
    base, tree = WORK / ws / "base", WORK / ws / "tree"
    added, modified, removed = changes(ws)
    conflicts = []
    for name in added:
        destination = ROOT / name
        if destination.exists() and destination.read_bytes() != (tree / name).read_bytes():
            conflicts.append(f"{name} (added on both sides; left as it was)")
            continue
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(tree / name, destination)
    for name in modified:
        ours = ROOT / name
        if not ours.exists():
            conflicts.append(f"{name} (removed here, changed by {ws}; left removed)")
            continue
        if ours.read_bytes() == (base / name).read_bytes():
            shutil.copyfile(tree / name, ours)
            continue
        # Line endings are normalised for the comparison and restored afterwards, so they do not read as conflicts.
        crlf = b"\r\n" in ours.read_bytes()
        scratch = WORK / ws / "merge"
        scratch.mkdir(exist_ok=True)
        parts = []
        for label, source in (("ours", ours), ("base", base / name), ("theirs", tree / name)):
            (scratch / label).write_bytes(source.read_bytes().replace(b"\r\n", b"\n"))
            parts.append(str(scratch / label))
        result = subprocess.run(["git", "merge-file", "-p", *parts], capture_output=True)
        if result.returncode != 0:
            conflicts.append(f"{name} (conflict; left as it was)")
            continue
        ours.write_bytes(result.stdout.replace(b"\n", b"\r\n") if crlf else result.stdout)
    for name in removed:
        conflicts.append(f"{name} (removed by {ws}; not applied, remove by hand after review)")
    print(f"{ws}: {len(added)} added, {len(modified)} modified, {len(removed)} removed, {len(conflicts)} needing attention")
    for line in conflicts:
        print("  ", line)
    return 1 if conflicts else 0


def main() -> int:
    if len(sys.argv) < 3 or sys.argv[1] not in {"create", "diff", "merge"} or not sys.argv[2].isalnum():
        sys.exit(__doc__)
    command, ws = sys.argv[1], sys.argv[2]
    if command == "create":
        create(ws, "--datasets" in sys.argv, "--node-modules" in sys.argv)
        return 0
    if command == "diff":
        for label, names in zip(("added", "modified", "removed"), changes(ws)):
            for name in names:
                print(label, name)
        return 0
    return merge(ws)


if __name__ == "__main__":
    sys.exit(main())
