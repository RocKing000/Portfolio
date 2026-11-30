"""
How well does the workflow find the files a past change actually touched?

    python evaluate.py --commits 12                 local only: candidate ranking, nothing sent
    python evaluate.py --case SHA "the request"     your own wording for a commit (repeatable)
    python evaluate.py --case SHA "..." --use-model also ask the configured model for a design
                                                    (sends excerpts; costs money)

Each commit is searched as the repository was just before it. The target repository is only read.
"""
import argparse
import subprocess
import sys
from pathlib import Path

HOME = Path(__file__).resolve().parent
sys.path.insert(0, str(HOME / "src" / "agents"))

from shared.contracts import Design, Discovery  # noqa: E402
from shared.json_utils import parse_llm_json  # noqa: E402
from shared.runtime import context  # noqa: E402
from shared.runtime.guard import PathGuard  # noqa: E402
from shared.runtime.model import FakeModel  # noqa: E402
from shared.runtime.profile import default_project, load_profile  # noqa: E402
from shared.runtime.providers import load_model  # noqa: E402
from shared.runtime.settings import load_settings  # noqa: E402


def git(repo: Path, *args: str) -> str:
    return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True,
                          text=True, encoding="utf-8", errors="replace").stdout


def changed_files(repo: Path, sha: str, guard: PathGuard) -> list[str]:
    """Files the commit modified that existed before it and that the workflow may edit."""
    names = git(repo, "diff-tree", "-r", "--no-commit-id", "--name-only", "--diff-filter=M",
                "--no-renames", "--relative", sha).splitlines()
    return [n for n in names if guard.may_write(n)]


def recent_cases(repo: Path, count: int, guard: PathGuard) -> list[tuple[str, str]]:
    cases = []
    for line in git(repo, "log", "--no-merges", "-300", "--format=%h%x09%s").splitlines():
        sha, subject = line.split("\t", 1)
        if not subject.startswith(("feat", "fix")):
            continue
        if 1 <= len(changed_files(repo, sha, guard)) <= 8:
            cases.append((sha, subject.split(":", 1)[-1].strip()))
        if len(cases) == count:
            break
    return cases


def with_model(profile, guard, model, request: str, found) -> tuple[set[str], int]:
    tokens = 0

    def ask(agent, schema, task):
        nonlocal tokens
        reply = model.complete(agent, task)
        tokens += reply.input_tokens + reply.output_tokens
        return schema.model_validate(parse_llm_json(reply.text))

    base = {"request": request, "conventions": profile.context_notes}
    listed = [{"path": c.path, "matched_words": list(c.terms)} for c in found]
    picked = ask("discovery", Discovery, {**base, "candidates": listed, "most_files": profile.budget["max_files"]})
    files = [f for f in picked.files if f in {c.path for c in found}]
    selection = context.excerpts(guard, files, context.search_terms(request) + picked.search_terms[:5])
    design = ask("design", Design, {**base, "excerpts": [e.__dict__ for e in selection.excerpts]})
    return {f.path.replace("\\", "/") for f in design.files}, tokens


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--project", default="")
    parser.add_argument("--repository")
    parser.add_argument("--commits", type=int, default=10)
    parser.add_argument("--case", nargs=2, action="append", metavar=("SHA", "REQUEST"))
    parser.add_argument("--use-model", action="store_true")
    args = parser.parse_args()

    project = default_project(HOME / "projects", args.project)
    profile = load_profile(HOME / "projects" / project, repository=args.repository)
    repo = profile.repository
    limit = profile.budget["max_files"]
    model = None
    if args.use_model:
        settings = load_settings(HOME)
        if settings.provider == "fake":
            parser.error("--use-model needs a real provider in .env (see .env.example)")
        model = load_model(settings, FakeModel())

    cases = args.case or recent_cases(repo, args.commits, PathGuard(profile))
    totals = {"changed": 0, "offered": 0, "top": 0, "designed": 0}
    for sha, request in cases:
        guard = PathGuard(profile, revision=f"{sha}~1")
        actual = set(changed_files(repo, sha, PathGuard(profile)))
        if not actual:
            print(f"{sha}: no editable files, skipped")
            continue
        found = context.candidates(guard, request)
        ranked = [c.path for c in found]
        offered, top = actual & set(ranked), actual & set(ranked[:limit])
        totals["changed"] += len(actual)
        totals["offered"] += len(offered)
        totals["top"] += len(top)
        line = f"{sha}  changed {len(actual):2}  in top {limit}: {len(top):2}  in candidates: {len(offered):2}"
        if model:
            designed, tokens = with_model(profile, guard, model, request, found)
            totals["designed"] += len(actual & designed)
            line += f"  named by design: {len(actual & designed):2} of {len(designed)} named, {tokens} tokens"
        print(f"{line}  | {request[:60]}")

    if totals["changed"]:
        share = lambda key: f"{totals[key]}/{totals['changed']} ({totals[key] / totals['changed']:.0%})"
        print(f"\nChanged files found in top {limit}: {share('top')}; in candidates: {share('offered')}"
              + (f"; named by the design: {share('designed')}" if model else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
