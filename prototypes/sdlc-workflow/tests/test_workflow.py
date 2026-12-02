import json
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src" / "agents"))

from shared.json_utils import parse_llm_json, parse_llm_json_or  # noqa: E402
from shared.runtime import cli, context  # noqa: E402
from shared.runtime.guard import AccessDenied, PathGuard, find_secrets  # noqa: E402
from shared.runtime.model import FakeModel, ModelReply  # noqa: E402
from shared.runtime.profile import load_profile  # noqa: E402
from shared.runtime.runstore import RunStore  # noqa: E402

# Built from pieces so this file does not itself look like it holds a key.
FAKE_KEY = "sk-" + "ant-" + "x" * 30


def make_repo(folder: Path, files: dict[str, str]) -> Path:
    for name, text in files.items():
        (folder / name).parent.mkdir(parents=True, exist_ok=True)
        (folder / name).write_text(text, encoding="utf-8")
    for args in (["init", "-q"], ["add", "-A", "-f"]):
        subprocess.run(["git", "-C", str(folder), *args], check=True, capture_output=True)
    return folder


@pytest.fixture
def repo(tmp_path):
    filler = "".join(f"const filler{i} = {i};\n" for i in range(300))
    return make_repo(tmp_path / "repo", {
        "src/pages/Research.jsx": filler + "export const readingTime = 1;\n" + filler,
        "src/auth/session.js": "export const readingSession = 1;\n",
        "src/config.js": f'const readingTime = "{FAKE_KEY}";\n',
        "db/migrations/001_x.sql": "-- invoices table\n",
        ".env": "readingTime=topsecret\n",
        "data/private/client.md": "readingTime for a client\n",
        "dist/app.js": "readingTime\n",
        "notes/private.txt": "readingTime\n",
    })


@pytest.fixture
def home(tmp_path):
    shutil.copytree(ROOT / "projects" / "example", tmp_path / "home" / "projects" / "example")
    return tmp_path / "home"


@pytest.fixture
def guard(repo):
    return PathGuard(load_profile(ROOT / "projects" / "example", repository=repo))


def pick(guard, request):
    files = [c.path for c in context.candidates(guard, request)]
    return context.excerpts(guard, files, context.search_terms(request))


def run(home, *args):
    return cli.main(list(args), home=home)


def only_item(home) -> RunStore:
    (folder,) = (home / "runs").iterdir()
    return RunStore(home / "runs", folder.name)


def start(home, repo, request="Show readingTime on research pages") -> RunStore:
    assert run(home, "new", request, "--repository", str(repo)) == 0
    return only_item(home)


def waiting_at(home, capsys, item) -> str:
    capsys.readouterr()
    assert run(home, "status", item.id) == 0
    return capsys.readouterr().out


# the whole pipeline

def test_passes_every_stage_and_stops_at_each_gate(home, repo, capsys):
    item = start(home, repo)
    # Every command opens the checkpoint afresh, as after a restart.
    for gate, made in [("gate r", "requirements.md"), ("gate d", "design.md"), ("gate t", "test-report.md")]:
        out = waiting_at(home, capsys, item)
        assert gate in out
        assert (item.folder / made).exists()
        assert not (item.folder / "pull-request.md").exists()
        ack = ["--acknowledge"] if "--acknowledge" in out else []
        assert run(home, "approve", item.id, *ack) == 0
    assert (item.folder / "pull-request.md").exists()
    assert "All gates approved" in waiting_at(home, capsys, item)
    assert run(home, "approve", item.id) == 1  # nothing left to approve
    assert [a["gate"] for a in item.read_log("approvals")] == ["gate_r", "gate_d", "gate_t"]
    assert {c["agent"] for c in item.read_log("costs")} == {"discovery", "requirements", "design", "design_review", "developer", "tester"}


def test_leaves_the_target_repository_untouched(home, repo):
    status = lambda: subprocess.run(["git", "-C", str(repo), "status", "--porcelain"], capture_output=True, text=True).stdout
    before = status()
    item = start(home, repo)
    for _ in range(3):
        run(home, "approve", item.id, "--acknowledge")
    assert status() == before


@pytest.mark.parametrize("gate_number, artefact", [(0, "requirements.md"), (1, "design.md"), (2, "test-report.md")])
def test_a_rejection_returns_to_that_stage_with_the_comment(home, repo, capsys, gate_number, artefact):
    item = start(home, repo)
    for _ in range(gate_number):
        assert run(home, "approve", item.id, "--acknowledge") == 0
    before = waiting_at(home, capsys, item)
    assert run(home, "reject", item.id, "--comment", "make it smaller") == 0
    assert waiting_at(home, capsys, item) == before  # same gate again
    assert "revised after: make it smaller" in (item.folder / artefact).read_text(encoding="utf-8")


def test_a_rejection_needs_a_comment(home, repo):
    item = start(home, repo)
    assert run(home, "reject", item.id, "--comment", "  ") == 1
    assert item.read_log("approvals") == []


def test_a_protected_change_needs_an_acknowledgement(home, repo, capsys):
    item = start(home, repo, "Rename the invoices table")
    run(home, "approve", item.id)
    assert "approval needs --acknowledge" in waiting_at(home, capsys, item)
    assert run(home, "approve", item.id) == 1
    assert "gate d" in waiting_at(home, capsys, item)
    assert run(home, "approve", item.id, "--acknowledge") == 0
    assert "gate t" in waiting_at(home, capsys, item)


def test_development_outside_the_approved_files_goes_back_to_the_design_gate(home, repo, capsys, monkeypatch):
    class Strays(FakeModel):
        strayed = False

        def complete(self, agent, task):
            if agent == "developer" and not Strays.strayed:
                Strays.strayed = True
                return ModelReply(json.dumps({"summary": "s", "files": ["src/other.js"]}), "fake")
            return super().complete(agent, task)

    monkeypatch.setattr(cli, "FakeModel", Strays)
    item = start(home, repo)
    run(home, "approve", item.id)
    assert run(home, "approve", item.id, "--acknowledge") == 0
    assert "gate d" in waiting_at(home, capsys, item)
    assert "src/other.js" in (item.folder / "design.md").read_text(encoding="utf-8")
    assert not (item.folder / "changes.md").exists()


@pytest.mark.parametrize("path", [".env", "dist/app.js", "../outside.js", "data/private/client.md"])
def test_a_design_may_not_name_a_refused_file(home, repo, capsys, monkeypatch, path):
    class Reaches(FakeModel):
        def complete(self, agent, task):
            if agent == "design":
                return ModelReply(json.dumps({
                    "approach": "a", "files": [{"path": path, "change": "c"}],
                    "test_plan": ["t"], "rollback": "r"}), "fake")
            return super().complete(agent, task)

    monkeypatch.setattr(cli, "FakeModel", Reaches)
    item = start(home, repo)
    assert run(home, "approve", item.id) == 1
    assert "may not be changed" in capsys.readouterr().err
    assert not (item.folder / "design.md").exists()


def test_resumes_after_a_failure_part_way(home, repo, capsys, monkeypatch):
    class Offline(FakeModel):
        def complete(self, agent, task):
            if agent == "design":
                raise RuntimeError("model unreachable")
            return super().complete(agent, task)

    item = start(home, repo)
    monkeypatch.setattr(cli, "FakeModel", Offline)
    assert run(home, "approve", item.id) == 1
    assert "Interrupted before: design" in waiting_at(home, capsys, item)
    monkeypatch.setattr(cli, "FakeModel", FakeModel)
    assert run(home, "resume", item.id) == 0
    assert "gate d" in waiting_at(home, capsys, item)
    assert len([a for a in item.read_log("approvals")]) == 1  # the approval was not asked for twice


def test_refuses_an_id_that_points_elsewhere(home):
    assert run(home, "show", "..", "intake") == 1
    assert run(home, "approve", "../../x") == 1


# what a model may see

@pytest.mark.parametrize("path", [
    ".env", ".ENV", ".env.", ".env ", ".env::$DATA", "src/../.env", "../x", "/etc/passwd",
    "C:/Windows/win.ini", "data/PRIVATE/client.md", "DATA/Private/client.md", "notes/private.txt",
    "dist/app.js", ".git/config", "secrets/pooler-url",
])
def test_guard_refuses(guard, path):
    assert not guard.may_read(path)
    with pytest.raises(AccessDenied):
        guard.read_lines(path)


def test_sends_excerpts_not_whole_files(guard):
    selection = pick(guard, "Show readingTime on research pages")
    assert {e.path for e in selection.excerpts} <= {"src/pages/Research.jsx", "src/auth/session.js"}
    page = next(e for e in selection.excerpts if e.path == "src/pages/Research.jsx")
    assert "readingTime" in page.text
    assert page.end - page.start + 1 <= guard.profile.budget["max_lines_per_file"]
    assert sum(len(e.text) for e in selection.excerpts) <= guard.profile.budget["max_characters"]


def test_withholds_text_that_looks_like_a_secret(guard):
    selection = pick(guard, "Show readingTime")
    assert FAKE_KEY not in "".join(e.text for e in selection.excerpts)
    assert [w["path"] for w in selection.withheld] == ["src/config.js"]
    assert FAKE_KEY not in json.dumps(selection.withheld)


def test_records_what_was_sent_and_never_the_secret(home, repo):
    item = start(home, repo)
    first = next(c for c in item.read_log("context") if c["agent"] == "requirements")
    assert first["sent"] and all("text" not in sent for sent in first["sent"])
    for file in item.folder.iterdir():
        assert FAKE_KEY.encode() not in file.read_bytes(), file.name


def test_will_not_send_a_request_containing_a_secret(home, repo, capsys):
    assert run(home, "new", f"use {FAKE_KEY}", "--repository", str(repo)) == 1
    assert "refusing to send" in capsys.readouterr().err


@pytest.mark.parametrize("text", [
    "postgres://app:hunter2pass@db.example/app", "-----BEGIN PRIVATE KEY-----",
    "const API_KEY = 'abcd1234abcd1234abcd';",
])
def test_recognises_secrets(text):
    assert find_secrets(text)


def test_does_not_flag_ordinary_code(guard):
    assert not find_secrets('const apiKey = Deno.env.get("RESEND_API_KEY");')


def test_every_matching_class_applies_highest_first(guard):
    names = [c.name for c in guard.profile.classify(["src/gateway/index.ts", "src/a.js"])]
    assert names == ["protected", "web"]
    assert guard.profile.classify(["db/migrations/001_x.sql"])[0].needs_acknowledgement
    assert [c.name for c in guard.profile.classify(["db/migrations/002_x.sql"])] == ["database"]


@pytest.mark.parametrize("reply", [
    '{"a": 1}', '```json\n{"a": 1}\n```', 'Here it is:\n```\n{"a": 1}\n```\nDone.', 'Sure. {"a": 1} Hope that helps.',
])
def test_reads_json_however_it_is_wrapped(reply):
    assert parse_llm_json(reply) == {"a": 1}


def test_no_json_is_an_error():
    with pytest.raises(json.JSONDecodeError):
        parse_llm_json("I could not do that.")


@pytest.mark.parametrize("reply", ["no json here", "[1, 2]", '{"broken": '])
def test_falls_back_when_the_reply_is_not_the_expected_json(reply):
    assert parse_llm_json_or(reply, {"requirements": []}) == {"requirements": []}
