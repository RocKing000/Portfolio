# triNetra Research

triNetra is an independent research company building structured knowledge products for institutional decision-making. Its analytical method, PaaF (Patterns as a Framework), reads any domain through four lenses: what the domain is (X), what scale it operates at (Y), what specific use case is in play (Z), and how the people making decisions actually perceive it (P).

Research: [trinetra.life](https://trinetra.life) | Venture: [trinetrarv.com](https://trinetrarv.com)

---

## tN Playground

An MCP-based platform connecting external AI clients (Claude, ChatGPT) to structured reasoning workflows. Built and deployed independently.

**Engineering:** Deno Edge Functions on Supabase, Vercel hosting, OAuth 2.1 with PKCE, MCP JSON-RPC 2.0 gateway with protocol negotiation serving both Claude (initialize handshake) and ChatGPT (stateless 2026-07-28 spec) from a single stateless function. Scoped authorization via product-level entitlement enforcement. Persistent artifact storage and retrieval.

**Explorer** is the first live mode: a four-phase, prompt-driven reasoning workflow that structures how an AI thinks through a problem. Instead of a freeform response, the user gets a diagnosis of what the problem actually is, what pattern is driving it, and what needs to change first.

**Stock Watchlist** is a user-configurable MCP tool built on React, Python FastAPI and PostgreSQL, with automated weekly watchlist retrieval based on user-defined criteria from NSE.

---

## Platforms

Eagle Insight Platform was triNetra's first research platform, applying PaaF to AI and Organisational Intelligence. It is retired as a commercial offering and stands as a reference knowledge asset.

```
triNetra Research Ecosystem

Eagle Insight Platform          Reference knowledge asset (retired as commercial offering)
    Organisation Intelligence
    Alignment Intelligence
    Portfolio Intelligence

Energy Insight Platform         Research phase
Manufacturing Insight Platform  Research phase
Infrastructure Insight Platform Research phase
Defence Insight Platform        Research phase
```

---

## Current Commercial Offer: Framework Building

Applying PaaF directly so an organisation builds a validated framework of its own (for example a governance framework for an internal LLM or agent system) rather than receiving the Eagle Framework as a fixed instrument.

---

## Directory

| Section | Purpose |
|---|---|
| [platforms/](platforms/) | Eagle Insight Platform: three intelligence domains, full documentation |
| [ecosystem/](ecosystem/) | All five platforms: reference and research-phase |
| [architecture/](architecture/) | Why triNetra is built the way it is |
| [research-philosophy/](research-philosophy/) | The principles governing the research and methodology |
| [methodology/](methodology/) | Patterns as a Framework (PaaF), four phases, XYZP criteria |
| [research/](research/) | Active and submitted research studies |
| [case-studies/](case-studies/) | Eagle assessment output |
| [roadmap/](roadmap/) | Research directions |

---

## Contact

shubham@trinetra.life
