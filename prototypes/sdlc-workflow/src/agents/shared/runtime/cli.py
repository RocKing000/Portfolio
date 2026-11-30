"""
Run one change through the workflow from the command line.

    sdlc.py new "Show the reading time on research pages"
    sdlc.py status [ID]
    sdlc.py show ID {intake,requirements,design,changes,test-report,pull-request}
    sdlc.py approve ID [--comment TEXT] [--acknowledge]
    sdlc.py reject ID --comment TEXT
    sdlc.py resume ID          continue after an interruption
"""
from __future__ import annotations

import argparse
import subprocess
import sys
from contextlib import contextmanager
from pathlib import Path

from langgraph.checkpoint.sqlite import SqliteSaver
from langgraph.types import Command

from .graph import WorkflowError, build_graph
from .model import FakeModel
from .profile import default_project, load_profile
from .providers import load_model
from .runstore import RunStore
from .settings import Settings, load_settings

HOME = Path(__file__).resolve().parents[4]
ARTEFACTS = ["intake", "requirements", "design", "changes", "test-report", "pull-request"]
STAGE_FILE = {"requirements": "requirements.md", "design": "design.md", "testing": "test-report.md"}


@contextmanager
def _open(home: Path, store: RunStore, settings: Settings | None = None):
    """Without settings the graph is only for looking at state; it cannot reach a real model."""
    item = store.read_json("work-item.json")
    profile = load_profile(home / "projects" / item["project"], repository=item["repository"])
    settings = settings or Settings()
    with SqliteSaver.from_conn_string(str(store.checkpoint)) as saver:
        graph = build_graph(profile, store, load_model(settings, FakeModel()), FakeModel(),
                            settings.max_tokens_per_item).compile(checkpointer=saver)
        yield graph, {"configurable": {"thread_id": store.id}, "recursion_limit": 100}


def _in_git(folder: Path) -> bool:
    """True for a repository or any folder inside one."""
    return folder.is_dir() and subprocess.run(
        ["git", "-C", str(folder), "rev-parse", "--is-inside-work-tree"], capture_output=True,
    ).returncode == 0


def _pending(snapshot) -> dict | None:
    for task in snapshot.tasks:
        for waiting in task.interrupts:
            return waiting.value
    return None


def _describe(settings: Settings) -> str:
    if settings.provider == "fake":
        return "fake model: placeholder output, nothing sent anywhere"
    return (f"{settings.provider} {settings.model}: excerpts are sent for requirements and design; "
            "development and testing are placeholders")


def _report(store: RunStore, snapshot, settings: Settings) -> None:
    gate = _pending(snapshot)
    print(f"Work item: {store.id}   ({_describe(settings)})")
    if gate:
        print(f"Waiting for you at {gate['gate'].replace('_', ' ')}: {gate['stage']}")
        print(f"  Read:    {store.folder / STAGE_FILE[gate['stage']]}")
        extra = " --acknowledge" if gate["needs_acknowledgement"] else ""
        if extra:
            print(f"  This change is {', '.join(gate['classes'])}: approval needs --acknowledge")
        print(f"  Approve: sdlc.py approve {store.id}{extra}")
        print(f'  Reject:  sdlc.py reject {store.id} --comment "what to change"')
    elif snapshot.next:
        print(f"Interrupted before: {', '.join(snapshot.next)}. Continue: sdlc.py resume {store.id}")
    elif snapshot.values.get("status") == "ready_for_pull_request":
        print(f"All gates approved. Pull request text: {store.folder / 'pull-request.md'}")
    else:
        print("Not started.")


def _existing(runs: Path, run_id: str) -> RunStore:
    store = RunStore(runs, run_id)
    if not (store.folder / "work-item.json").exists():
        raise WorkflowError(f"no such work item: {run_id}")
    return store


def main(argv: list[str] | None = None, home: Path = HOME) -> int:
    parser = argparse.ArgumentParser(prog="sdlc.py", description="Run a change through the SDLC workflow.")
    commands = parser.add_subparsers(dest="command", required=True)
    new = commands.add_parser("new", help="start a work item")
    new.add_argument("request")
    new.add_argument("--project", default="")
    new.add_argument("--repository", help="use another copy of the project repository")
    commands.add_parser("status", help="list work items, or show one").add_argument("id", nargs="?")
    show = commands.add_parser("show", help="print an artefact")
    show.add_argument("id")
    show.add_argument("artefact", choices=ARTEFACTS)
    approve = commands.add_parser("approve", help="approve the waiting gate")
    approve.add_argument("id")
    approve.add_argument("--comment", default="")
    approve.add_argument("--acknowledge", action="store_true", help="accept the extra risk of this change class")
    reject = commands.add_parser("reject", help="send the work back")
    reject.add_argument("id")
    reject.add_argument("--comment", required=True)
    commands.add_parser("resume", help="continue after an interruption").add_argument("id")
    args = parser.parse_args(argv)

    runs = home / "runs"
    try:
        if args.command == "new":
            if not args.request.strip():
                raise WorkflowError("describe the change")
            project = default_project(home / "projects", args.project)
            profile = load_profile(home / "projects" / project, repository=args.repository)
            if not _in_git(profile.repository):
                raise WorkflowError(f"not a git repository: {profile.repository}")
            settings = load_settings(home)  # fail before creating anything if it is incomplete
            store = RunStore.create(runs, args.request)
            store.write_json("work-item.json", {
                "request": args.request.strip(), "project": project,
                "repository": str(profile.repository),
            })
            with _open(home, store, settings) as (graph, config):
                graph.invoke({"request": args.request.strip()}, config)
                _report(store, graph.get_state(config), settings)
            return 0

        if args.command == "status" and not args.id:
            items = sorted(p for p in runs.glob("*") if (p / "work-item.json").exists()) if runs.exists() else []
            for folder in items:
                store = RunStore(runs, folder.name)
                with _open(home, store) as (graph, config):
                    snapshot = graph.get_state(config)
                gate = _pending(snapshot)
                where = gate["gate"] if gate else ("interrupted" if snapshot.next else snapshot.values.get("status", "new"))
                print(f"{folder.name}  {where}")
            if not items:
                print("No work items.")
            return 0

        store = _existing(runs, args.id)
        if args.command == "show":
            path = store.folder / f"{args.artefact}.md"
            if not path.exists():
                raise WorkflowError(f"{args.artefact} has not been produced yet")
            print(path.read_text(encoding="utf-8"))
            return 0

        settings = load_settings(home)
        with _open(home, store, settings) as (graph, config):
            snapshot = graph.get_state(config)
            gate = _pending(snapshot)
            if args.command in ("approve", "reject"):
                if not gate:
                    raise WorkflowError("no gate is waiting for a decision")
                if args.command == "reject" and not args.comment.strip():
                    raise WorkflowError("a rejection needs a comment")
                acknowledged = getattr(args, "acknowledge", False)
                if args.command == "approve" and gate["needs_acknowledgement"] and not acknowledged:
                    raise WorkflowError(f"this change is {', '.join(gate['classes'])}: add --acknowledge")
                graph.invoke(Command(resume={
                    "action": args.command, "comment": args.comment, "acknowledged": acknowledged,
                }), config)
            elif args.command == "resume":
                if gate or not snapshot.next:
                    print("Nothing to resume.")
                else:
                    graph.invoke(None, config)
            _report(store, graph.get_state(config), settings)
        return 0
    except (WorkflowError, ValueError, RuntimeError, OSError) as error:
        print(f"error: {error}", file=sys.stderr)
        return 1
