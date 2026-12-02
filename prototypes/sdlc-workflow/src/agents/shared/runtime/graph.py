"""
The pipeline:

    intake -> requirements -> [gate R] -> design -> [gate D] -> development -> testing -> [gate T]

A rejection returns to the stage that produced the work, with your comment. Development that
needs a file outside the approved list goes back through design to gate D. Nothing here
writes to the target repository, pushes, deploys or runs SQL.
"""
from __future__ import annotations

from functools import lru_cache
from typing import Any, TypedDict

from langgraph.graph import END, START, StateGraph
from langgraph.types import interrupt
from pydantic import BaseModel

from shared.contracts import Changes, Design, DesignReview, Discovery, Requirements, TestReport
from shared.json_utils import parse_llm_json

from . import context
from .guard import LIMITED, PathGuard
from .model import Model
from .profile import Profile, matches
from .runstore import RunStore

DESIGN_ATTEMPTS = 3
GATES = {"gate_r": "requirements", "gate_d": "design", "gate_t": "testing"}


class WorkflowError(Exception):
    pass


class State(TypedDict, total=False):
    request: str
    files: list[str]  # chosen by discovery; excerpts come only from these
    terms: list[str]
    feedback: dict[str, list[str]]  # stage -> every rejection comment, oldest first
    requirements: dict
    design: dict
    design_review: dict
    classes: list[str]
    needs_acknowledgement: bool
    changes: dict
    test_report: dict
    round: int
    next_step: str
    status: str


def _with_feedback(state: State, stage: str, comment: str) -> dict[str, list[str]]:
    feedback = {k: list(v) for k, v in state.get("feedback", {}).items()}
    feedback.setdefault(stage, []).append(comment)
    return feedback


def build_graph(profile: Profile, store: RunStore, model: Model, builder: Model,
                max_tokens: int) -> StateGraph:
    """
    ``model`` finds files, writes requirements and designs. ``builder`` stands in for the
    development and testing stages, which do not write or run anything yet.
    """
    guard = PathGuard(profile)
    select = lru_cache(maxsize=1)(
        lambda files, terms: context.excerpts(guard, list(files), list(terms)))

    def ask(agent: str, stage: str, state: State, schema: type[BaseModel], using: Model = model,
            **extra: Any) -> dict:
        used = sum(c["input_tokens"] + c["output_tokens"] for c in store.read_log("costs"))
        if used >= max_tokens:
            raise WorkflowError(f"this work item has used {used} tokens; the limit is {max_tokens}")
        if agent == "discovery":
            selection = context.Selection([], [])
        else:
            selection = select(tuple(state.get("files", [])), tuple(state.get("terms", [])))
        task = {
            "request": state["request"],
            "conventions": profile.context_notes,
            "excerpts": [{"path": e.path, "start": e.start, "end": e.end, "text": e.text} for e in selection.excerpts],
            "feedback": state.get("feedback", {}).get(stage, []),
            **extra,
        }
        # Everything in the task leaves this machine with a real model, so check all of it.
        outgoing = {k: v for k, v in task.items() if k != "excerpts"}
        kinds = context.find_secrets(repr(outgoing))
        if kinds:
            raise WorkflowError(f"refusing to send a task that seems to contain a secret: {', '.join(kinds)}")
        store.append("context", {
            "stage": stage, "agent": agent,
            "sent": [e.record() for e in selection.excerpts],
            "withheld": selection.withheld,
        })
        reply = using.complete(agent, task)
        store.append("costs", {
            "stage": stage, "agent": agent, "model": reply.model,
            "input_tokens": reply.input_tokens, "output_tokens": reply.output_tokens,
            "cost_usd": reply.cost_usd,
        })
        try:
            return schema.model_validate(parse_llm_json(reply.text)).model_dump()
        except ValueError as error:  # covers bad JSON and a reply of the wrong shape
            raise WorkflowError(f"{agent} reply was not usable: {error}") from error

    def save(name: str, title: str, data: dict) -> None:
        store.write_json(f"{name}.json", data)
        store.write_text(f"{name}.md", f"# {title}\n\n{_markdown(data)}\n")

    def intake(state: State) -> dict:
        save("intake", "Work item", {"request": state["request"], "project": profile.name})
        return {"round": 0, "status": "running"}

    def discovery(state: State) -> dict:
        found = context.candidates(guard, state["request"])
        if not found:
            return {"files": [], "terms": context.search_terms(state["request"])}
        listed = [{"path": c.path, "matched_words": list(c.terms)} for c in found]
        result = ask("discovery", "discovery", state, Discovery, candidates=listed,
                     most_files=profile.budget["max_files"])
        # The model may only pick from what it was offered.
        offered = {c.path for c in found}
        files = [f for f in result["files"] if f in offered][: profile.budget["max_files"]]
        extra = [t.lower() for t in result["search_terms"][:5] if len(t) >= 3]
        terms = list(dict.fromkeys(context.search_terms(state["request"]) + extra))
        store.write_json("discovery.json", {"files": files, "terms": terms, "offered": listed})
        return {"files": files, "terms": terms}

    def requirements(state: State) -> dict:
        result = ask("requirements", "requirements", state, Requirements)
        save("requirements", "Requirements", result)
        return {"requirements": result}

    def design(state: State) -> dict:
        feedback = list(state.get("feedback", {}).get("design", []))
        problems: list[str] = []
        for _ in range(DESIGN_ATTEMPTS):
            draft_state = {**state, "feedback": {"design": feedback + problems}}
            result = ask("design", "design", draft_state, Design, requirements=state["requirements"])
            refused = [f["path"] for f in result["files"] if not _designable(f["path"])]
            if not refused:
                break
            problems = [f"These files may not be changed: {', '.join(refused)}"]
        else:
            raise WorkflowError(f"design kept naming files that may not be changed: {', '.join(refused)}")
        for planned in result["files"]:
            planned["path"] = guard.normalise(planned["path"])

        classes = profile.classify([f["path"] for f in result["files"]])
        review = ask("design_review", "design", state, DesignReview, design=result)
        names = [c.name for c in classes]
        save("design", "Design", {
            **result,
            "change_classes": names,
            "required_checks": sorted({check for c in classes for check in c.checks}),
            "review_concerns": review["concerns"],
        })
        return {
            "design": result,
            "design_review": review,
            "classes": names,
            "needs_acknowledgement": any(c.needs_acknowledgement for c in classes),
        }

    def _designable(path: str) -> bool:
        if guard.may_write(path):
            return True
        # Content records are read-only context unless the change is a content change.
        content = profile.classes.get("content")
        return bool(content) and guard.access(path) == LIMITED and matches(guard.normalise(path), content.paths)

    def development(state: State) -> dict:
        result = ask("developer", "development", state, Changes, using=builder, design=state["design"])
        approved = {f["path"] for f in state["design"]["files"]}
        outside = sorted(set(result["files"]) - approved)
        if outside:
            comment = f"Development needs files that were not approved: {', '.join(outside)}"
            return {"next_step": "design", "feedback": _with_feedback(state, "design", comment)}
        save("changes", "Changes", result)
        return {"changes": result, "next_step": "testing", "round": state["round"] + 1}

    def testing(state: State) -> dict:
        checks = sorted({check for name in state["classes"] for check in profile.classes[name].checks})
        result = ask("tester", "testing", state, TestReport, using=builder, design=state["design"],
                     changes=state["changes"], checks=checks,
                     # A rejection at gate T is filed under development; the tester needs it too.
                     feedback=state.get("feedback", {}).get("development", []))
        save("test-report", f"Test report, round {state['round']}", result)
        return {"test_report": result}

    def gate(name: str, on_approve: str, on_reject: str):
        stage = GATES[name]

        def node(state: State) -> dict:
            needs_ack = name == "gate_d" and state.get("needs_acknowledgement", False)
            decision = interrupt({"gate": name, "stage": stage, "needs_acknowledgement": needs_ack,
                                  "classes": state.get("classes", [])})
            # Runs only once a decision arrives.
            approved = decision.get("action") == "approve"
            if approved and needs_ack and not decision.get("acknowledged"):
                store.append("approvals", {"gate": name, "action": "refused", "comment": "not acknowledged"})
                return {"next_step": name}
            if not approved and decision.get("action") != "reject":
                raise WorkflowError(f"unknown decision: {decision!r}")
            comment = (decision.get("comment") or "").strip()
            if not approved and not comment:
                raise WorkflowError("a rejection needs a comment")
            store.append("approvals", {"gate": name, "action": decision["action"], "comment": comment,
                                       "acknowledged": bool(decision.get("acknowledged"))})
            if approved:
                return {"next_step": on_approve}
            target = "development" if name == "gate_t" else stage
            return {"next_step": on_reject, "feedback": _with_feedback(state, target, comment)}

        return node

    def wrap_up(state: State) -> dict:
        lines = [
            f"# {state['request']}", "",
            state["changes"]["summary"], "",
            f"Change classes: {', '.join(state['classes'])}", "",
            "## Files", *[f"- {f}" for f in state["changes"]["files"]], "",
            "## Checks", *[f"- {c['name']}: {c['outcome']}" for c in state["test_report"]["checks"]], "",
            "Merging, building dist/, deploying and running SQL are done by the owner.",
        ]
        store.write_text("pull-request.md", "\n".join(lines) + "\n")
        return {"status": "ready_for_pull_request"}

    graph = StateGraph(State)
    for node_name, fn in [("intake", intake), ("discovery", discovery),
                          ("requirements", requirements), ("design", design),
                          ("development", development), ("testing", testing), ("wrap_up", wrap_up)]:
        graph.add_node(node_name, fn)
    graph.add_node("gate_r", gate("gate_r", "design", "requirements"))
    graph.add_node("gate_d", gate("gate_d", "development", "design"))
    graph.add_node("gate_t", gate("gate_t", "wrap_up", "development"))

    graph.add_edge(START, "intake")
    graph.add_edge("intake", "discovery")
    graph.add_edge("discovery", "requirements")
    graph.add_edge("requirements", "gate_r")
    graph.add_edge("design", "gate_d")
    graph.add_edge("testing", "gate_t")
    graph.add_edge("wrap_up", END)

    def follow(state: State) -> str:
        return state["next_step"]

    graph.add_conditional_edges("gate_r", follow, ["design", "requirements", "gate_r"])
    graph.add_conditional_edges("gate_d", follow, ["development", "design", "gate_d"])
    graph.add_conditional_edges("development", follow, ["testing", "design"])
    graph.add_conditional_edges("gate_t", follow, ["wrap_up", "development", "gate_t"])
    return graph


def _markdown(value: Any, depth: int = 0) -> str:
    pad = "  " * depth
    if isinstance(value, dict):
        parts = []
        for key, item in value.items():
            label = key.replace("_", " ")
            if isinstance(item, (dict, list)) and item:
                parts.append(f"{pad}- **{label}:**\n{_markdown(item, depth + 1)}")
            else:
                parts.append(f"{pad}- **{label}:** {item if item not in ([], {}, '') else 'none'}")
        return "\n".join(parts)
    if isinstance(value, list):
        return "\n".join(
            _markdown(item, depth) if isinstance(item, dict) else f"{pad}- {item}" for item in value
        )
    return f"{pad}{value}"
