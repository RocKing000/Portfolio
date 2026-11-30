# triNetra Research

triNetra is an independent research company (Udyam-registered) building structured knowledge products for institutional decision-making. Its analytical method, PaaF (Patterns as a Framework), reads any domain through four lenses: what the domain is (X), what scale it operates at (Y), what specific use case is in play (Z), and how the people making decisions actually perceive it (P).

Research: [trinetra.life](https://trinetra.life) | Venture: [trinetrarv.com](https://trinetrarv.com)

---

## tN Playground

An MCP-based platform connecting external AI clients (Claude, ChatGPT) to structured reasoning workflows, deployed as a live subscription product.

**Engineering:** Stateless Deno Edge Functions on Supabase, Vercel hosting, OAuth 2.1 with PKCE and dynamic client registration, MCP JSON-RPC 2.0 gateway with protocol negotiation serving both Claude (initialize handshake) and ChatGPT (stateless 2026-07-28 spec) from a single function. Scoped authorization via product-level entitlement enforcement. Persistent artifact storage and retrieval across sessions.

**Security:** OAuth/CORS hardening, CSP enforcement, Row Level Security across Supabase tables verified and documented with CWE classifications, severity-based prioritization, and residual-risk assessments. Adversarial security test suite covering 15 MCP-layer scenarios (nonce replay, cross-user isolation, source injection, pipeline slot leak, state machine completeness).

**CI/CD:** GitHub Actions with path-filtered connector contract tests on every push, scheduled live smoke check every 6 hours, secret scanning via TruffleHog, and a meta-test proving the guard catches deliberate breakage.

### Live

**Explorer** - Business research using PaaF. A four-phase, prompt-driven reasoning workflow that structures how an AI thinks through a problem: pattern identification, structural interpretation, diagnosis, and direction. Produces saved artifacts.

**Stock Watchlist** - User-configurable weekly NSE stock retrieval based on user-defined fundamentals (PE ratio, ROE, debt-to-equity). No ranking, no advisory. Built on React, Python FastAPI, and PostgreSQL.

### In Development

**Research Pipeline** - Five-phase structured academic research: Research Scoping, Literature Survey, Evidence Extraction, Claim Validation, Research Synthesis. Each phase produces a gated artifact; phases lock on approval.

**Data Analysis Pipeline** - Five-phase data analysis: Question Framing, Data Profiling, Exploratory Analysis, Insight Extraction, Decision Synthesis. Covers nine verticals (Financial, Marketing, Product, Sales, Customer, Operations, HR, Risk, ESG).

**Evaluation Pipeline** - Five-phase structural stress testing: Subject Definition, Criteria Formation, Stress Generation, Execution, Verdict Synthesis. Produces a go/no-go artifact.

---

## Research Output

### Recognition

- Designated Practitioner-Evaluator for work on Judgment Layer Theory | David A. Baldwin Fund | Helsinki Geoeconomics Society, Sep 2026
- Paper accepted for final presentation at INDAM 2027: "Structural Dependence of Indian Commercial Enterprises on Meta's Platform Ecosystem: A Pre- and Post-Pandemic Comparative Analysis" (Technology and Innovation Management track)

### Research Programmes

**EAD Research Programme** (External AI Dependence)
Five-paper programme examining structural consequences of enterprise AI platform dependency.

| Paper | Topic |
|---|---|
| EAD-2026-01 | External AI Dependence and Startup Survivability |
| EAD-2026-02 | The Judgment Layer |
| EAD-2026-03 | The Infrastructure Loop |
| EAD-2026-04 | PaaF in the Field |
| EAD-2026-05 | The Effective Life Problem |

**India Quantum Strategy Research Programme**
Three-paper programme on India's strategic positioning in quantum technology.

| Paper | Topic |
|---|---|
| IQS-2026-01 | National Innovation Conversion Index |
| IQS-2026-02 | Modular Open Systems Beyond Defence |
| IQS-2026-03 | India's Quantum Intelligence Strategy |

**Structural Reviews**
Institutional structural assessments of 70+ Indian companies across consumer tech, fintech, edtech, logistics, and deep tech, applying the Eagle Framework. Published at [trinetra.life/insights](https://trinetra.life/insights).

---

## Eagle Insight Platform

triNetra's first research platform, applying PaaF to AI and Organisational Intelligence. Retired as a commercial offering; documented as a reference knowledge asset.

Three intelligence domains: Organisation Intelligence, Alignment Intelligence, Portfolio Intelligence.

See [platforms/](platforms/) for full documentation.

---

## Directory

| Section | Purpose |
|---|---|
| [platforms/](platforms/) | Eagle Insight Platform documentation |
| [ecosystem/](ecosystem/) | All five platforms: reference and research-phase |
| [architecture/](architecture/) | Structural architecture of the ecosystem |
| [research-philosophy/](research-philosophy/) | Research principles and methodology governance |
| [methodology/](methodology/) | PaaF: four phases, XYZP criteria |
| [research/](research/) | Research programmes and published studies |
| [case-studies/](case-studies/) | Eagle assessment output |
| [roadmap/](roadmap/) | Research directions |

---

## Contact

shubham@trinetra.life
