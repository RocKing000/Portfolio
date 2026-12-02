"""
The original four component agents: every module imports, every graph compiles, and the state
keys their nodes write are declared. This does not run them. Services they would connect to
are replaced by stand-ins, so only mistakes in this repository's own code show up here.
"""
import importlib
import importlib.abc
import importlib.machinery
import subprocess
import sys
import textwrap
from pathlib import Path

AGENTS = Path(__file__).resolve().parents[1] / "src" / "agents"

# Run in a separate process so the stand-ins cannot affect other tests.
PROBE = textwrap.dedent(
    """
    import importlib, importlib.abc, importlib.machinery, pathlib, sys, types, typing
    from unittest.mock import MagicMock

    EXTERNAL = {"redis", "structlog", "anthropic", "openai", "mistralai", "google", "grpc", "aio_pika",
                "aiohttp", "presidio_analyzer", "presidio_anonymizer", "prometheus_client",
                "tenacity", "generated"}

    class Stub(types.ModuleType):
        __path__ = []
        def __getattr__(self, name):
            if name.startswith("__"):
                raise AttributeError(name)
            if name[0].isupper():
                value = type(name, (), {"__init__": lambda self, *a, **k: None,
                                        "__class_getitem__": classmethod(lambda cls, item: cls)})
            else:
                value = MagicMock(name=name)
            setattr(self, name, value)
            return value

    class Finder(importlib.abc.MetaPathFinder, importlib.abc.Loader):
        def find_spec(self, name, path=None, target=None):
            if name.split(".")[0] in EXTERNAL:
                return importlib.machinery.ModuleSpec(name, self, is_package=True)
        def create_module(self, spec):
            return Stub(spec.name)
        def exec_module(self, module):
            pass

    sys.meta_path.insert(0, Finder())
    sys.path.insert(0, ".")

    failures = []
    for path in sorted(pathlib.Path(".").rglob("*.py")):
        name = ".".join(path.with_suffix("").parts).removesuffix(".__init__")
        try:
            importlib.import_module(name)
        except Exception as error:
            failures.append(f"import {name}: {type(error).__name__}: {error}")

    states = {1: ("component1.state", "Component1State"), 2: ("component2.graph", "C2State"),
              3: ("component3.graph", "C3State"), 4: ("component4.graph", "C4State")}
    for number, (module, cls) in states.items():
        try:
            graph = getattr(importlib.import_module(f"component{number}.graph"), f"build_component{number}_graph")
            graph(MagicMock()).compile()
            keys = getattr(importlib.import_module(module), cls).__annotations__
            for key in ("operating_mode", "client_feedback", "current_agent"):
                assert key in keys, f"{cls} lacks {key}"
        except Exception as error:
            failures.append(f"component{number}: {type(error).__name__}: {error}")

    print("\\n".join(failures))
    sys.exit(1 if failures else 0)
    """
)


def test_every_module_imports_and_every_graph_compiles():
    result = subprocess.run([sys.executable, "-c", PROBE], cwd=AGENTS, capture_output=True, text=True)
    assert result.returncode == 0, result.stdout + result.stderr


def test_temperature_is_sent_only_when_asked_for():
    source = (AGENTS / "shared/llm_gateway/providers/anthropic_provider.py").read_text(encoding="utf-8")
    assert "if request.temperature is not None:" in source
    assert '"temperature": request.temperature' not in source
