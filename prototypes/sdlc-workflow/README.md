# SDLC Workflow: Multi-Agent Automation

Takes a software change through requirements, design, development and testing, and stops for
human approval after requirements, design and testing.

## Status

This is a prototype, built in two layers.

| Part | State |
|---|---|
| Command line workflow: stages, approval gates, resume | Works, covered by tests |
| Limits on what a model may see | Works, covered by tests |
| Requirements and design with a real model | Written for Anthropic, OpenAI and compatible servers. Tested with stand-ins only, not yet against a real model |
| Development and testing stages | Placeholders: no code is written and no check is run |
| Original four LangGraph agents | All modules import and all four graphs compile. Not run end to end |
| Full platform (gateway, services, web front end, infrastructure) | Early code, deferred. It does not currently build or run end to end |

Out of the box the model is a fake one that returns placeholder text, so nothing is sent anywhere.

## Quick start

Needs Python 3.11 and git. Developed on Windows.

    python -m venv .venv
    .venv\Scripts\python -m pip install -r requirements-workflow.txt
    .venv\Scripts\python sdlc.py new "Add a health check to the gateway"

Each command prints what to do next:

    sdlc.py status
    sdlc.py show <id> requirements
    sdlc.py approve <id>
    sdlc.py reject <id> --comment "what to change"
    sdlc.py resume <id>

By default the example project reads this folder's own code. To point it at another repository,
add `--repository <path>` to `new`.

Run the tests with `.venv\Scripts\python -m pytest tests`.

## How the workflow behaves

    request
      to discovery      choose the few files that matter
      to requirements   [your approval]
      to design         [your approval]
      to development
      to testing        [your approval]
      to a pull request description

* A rejection needs a comment and sends the work back to the stage that produced it.
* State is saved after every step, so a stopped run continues where it left off.
* If development needs a file the design did not list, the work returns to design approval.
* Riskier kinds of change need an explicit acknowledgement.

## What a model may see

* File names of likely candidates, then only the matching lines of the few chosen, within a budget.
* Only paths the project profile allows. Anything not listed is refused.
* Text that looks like it holds a secret is withheld. The check is pattern based and can miss one.
* Every excerpt handed over is recorded in the work item's folder.
* Text from the repository is marked as data, so instructions inside it should not be followed.

## Using a real model

Copy the `SDLC_` lines from `.env.example` into `.env` and fill in the provider, model and key.

| `SDLC_MODEL_PROVIDER` | For |
|---|---|
| `fake` (default) | Trying the workflow |
| `anthropic` | Claude |
| `openai` | OpenAI |
| `openai-compatible` | Any server with the same interface, including a local one |

A work item stops once it reaches `SDLC_MAX_TOKENS_PER_ITEM`.

## Adding a project

Copy `projects/example` and edit four files: the repository and budget, the path rules, the risk
classes and the project's conventions.

## Layout

    sdlc.py, evaluate.py     command line, and a score for how well files are found
    projects/                one profile per target project
    src/agents/shared/
        runtime/             pipeline, path guard, excerpt selection, model providers
        contracts/           what each stage must produce
        llm_gateway/         provider gateway used by the original agents
    src/agents/component1-4  original requirements, design, development and testing agents
    src/gateway/             C# .NET Ocelot gateway (deferred)
    src/services/            .NET services (deferred)
    src/frontend/            Angular dashboard (deferred)
    infrastructure/          RabbitMQ, Redis, MinIO, SQL Server, ELK, Prometheus, Grafana
    tests/

The Keycloak realm file that `docker-compose.yml` expects in `infrastructure/keycloak/` is not
included in this copy.

## Design documents

The four `Component` documents in this folder describe the intended behaviour of each stage. They
are the target, not a description of what is finished.
