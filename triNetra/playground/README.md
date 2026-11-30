# tN Playground - Source Files

Selected source files from the tN Playground backend. The platform connects external AI clients (Claude, ChatGPT) to structured reasoning workflows via MCP, deployed as Deno Edge Functions on Supabase.

---

## Files

### mcp-protocol.js

Pure protocol functions for MCP's Streamable HTTP transport. The gateway serves two protocol generations from a single stateless function:

- Claude uses the `initialize` / `notifications/initialized` handshake (older spec)
- ChatGPT uses the stateless 2026-07-28 spec: `server/discover`, `resultType` on every result, `ttlMs` / `cacheScope` on `tools/list`, server identity in `_meta`

Key exports: `negotiateProtocolVersion`, `isNotification`, `protocolHeaderProblem`, `resultEnvelope`, `LIST_CACHE_HINTS`, `discoverResult`.

No external dependencies. Unit tested in `tests/mcp-protocol.test.js`.

### mode-definitions.js

Single source of truth for every Playground mode: its purpose, PaaF-based progression stages, and guardrails. The Edge Function builds its mode guide text from this file at runtime.

Exports:
- `PAAF_PHASES` - the four PaaF phases (Problem Identification, Pattern and Framework Design, Structural Interpretation, Evolution Direction)
- `XYZP` - the XYZP interpretive criteria (Domain, Scale, Use Case, Perception)
- `PLAYGROUND_MODES` - full mode definitions for Explorer, Researcher, Reviewer, Learner, Research Pipeline (5 phases), Data Analysis Pipeline (5 phases + optional ingestion and predictive modeling), Evaluation Pipeline (5 phases), Approach Audit, Analysis, Testing
- `DOMAIN_REFERENCE_PATTERNS` - verified structural patterns injected into PaaF primary modes (AI Agent Engineering covered: four-layer application model, memory strategies, evaluation design, guardrail placement)
- `buildModeSystemPrompt(mode)` - assembles the full system prompt the gateway sends to the AI client for a given mode
- Pipeline phase sequence exports for all three pipelines

Depends on `../entity-definitions.js` (not included here, internal to the private repo).

### playground-plans.js

Product catalog for the Playground access grid. Defines every entitlement the platform can grant, with display labels, purpose lines, preview text, and routes.

Products:
- **Explorer** - self-serve subscription, permanent grant
- **Research Pipeline** - bundle + 5 individual phase entitlements, admin-granted
- **Data Analysis Pipeline** - bundle + 7 entitlements (5 core + Data Ingestion + Predictive Modeling), admin-granted, 9 verticals
- **Evaluation Pipeline** - bundle + 5 individual phase entitlements, admin-granted
- **Analysis** - open-ended DA mode, admin-granted
- **Testing** - open-ended evaluation mode, admin-granted
- **Stock Watchlist** - self-serve, 30-day expiry

---

## ci/

GitHub Actions workflows for the connector path.

### ci/connector-guard.yml

Path-filtered CI that runs on every push touching the connector path: Supabase functions, catalog, config, migrations, Vercel routing, mode definitions, and test files. Two jobs:

- `contract` - runs `npm run verify:connectors` on every push and every PR. Exercises the real gateway and OAuth server against a fake database, runs routing and discovery checks, and runs a self-test that proves the guard catches deliberate breakage.
- `smoke` - runs every 6 hours on a cron schedule and on demand via `workflow_dispatch`. Hits the live deployed connector path at trinetra.life to catch key rotations, platform changes, and Vercel/Supabase config drift that no commit-level test can detect.

Concurrency control: `cancel-in-progress: true` so a newer push on the same ref cancels an in-flight contract run.

### ci/ci.yml

Repository integrity checks on every push and PR:

- Prohibited internal codenames not present in source or built dist
- `Date.now()` not used as a generation seed in determinism-critical monitor pipeline files
- Retired RiskOpsBench infrastructure files remain absent
- `package.json` valid JSON
- LICENSE, CHANGELOG.md, CODE_OF_CONDUCT.md present
- Removed marketing claim not re-introduced in app pages
- All `esm.sh` CDN imports in Supabase edge functions covered by `import_map.json`
- TruffleHog secret scanning on the diff (verified secrets only)
