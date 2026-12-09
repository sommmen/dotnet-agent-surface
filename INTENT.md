# .NET Agent Surface intent

- **Scope:** sommmen/dotnet-agent-surface
- **Inherits:** [organization](https://github.com/sommmen/stallions/blob/main/intent/organization/INTENT.md)@bb77c33f
- **Status:** active

Strategic intent for this repository, loaded with the organization intent on every
evaluation. Feature intent lives in [`intent/features/`](intent/features/), one folder per
area in [`.github/areas.json`](.github/areas.json). Edit through the `strategic-intent` skill.

## Purpose

Expose a .NET application's existing capabilities to people and AI agents as an MCP server, a CLI and generated skill files, from one annotated catalog.

## DAS-ONECAT — One catalog, every surface

MCP tools, CLI commands, schemas and skill files are all derived from the same `OperationCatalog`; no surface carries its own copy of an operation's definition.

- **Type:** constraint
- **Strength:** MUST
- **Rationale:** Hand-maintained surfaces drift apart, which is the problem this library exists to remove.
- **Details:** [README.md](README.md#design-principles)
- **Status:** active

## DAS-EXPLICIT — Explicit exposure

Only methods the owner annotates, or a satellite deliberately maps, enter the catalog; nothing is exposed by reflection over a whole type or hub.

- **Type:** constraint
- **Strength:** MUST
- **Rationale:** Exposing an application to agents is a security decision that must never happen by accident.
- **Details:** [README.md](README.md#design-principles)
- **Status:** active

## DAS-SAFE — Safety is enforced once, in the shared invocation layer, and fails closed

Authentication, authorization, validation and confirmation live in the common invocation pipeline, so every surface enforces them identically and a missing or insufficient credential or confirmation denies the call.

- **Type:** policy
- **Strength:** MUST
- **Refines:** ORG-OBS-02
- **Rationale:** A rule enforced per adapter is bypassed by the adapter that forgets it.
- **Details:** [docs/development/safety-and-security.md](docs/development/safety-and-security.md)
- **Status:** active

## DAS-PROTO — Protocol output is never polluted

Protocol and machine-readable output (MCP stdout, structured CLI output) carries only that output; diagnostics and progress go to stderr.

- **Type:** constraint
- **Strength:** MUST
- **Refines:** ORG-OBS-05
- **Rationale:** One stray log line on stdout corrupts the JSON-RPC stream or breaks the parser reading it.
- **Details:** [docs/development/mcp-adapter.md](docs/development/mcp-adapter.md)
- **Status:** active

## DAS-TOKEN — Agent-facing output is token-efficient

Generated CLIs follow AXI conventions: compact TOON by default, minimal default projections, explicit truncation and next-step guidance, with a stable JSON mode for programs.

- **Type:** policy
- **Strength:** SHOULD
- **Refines:** ORG-FRUGAL, ORG-OOB-02
- **Rationale:** Agent context is a shared budget, and output an agent cannot act on is waste.
- **Details:** [docs/cli-usage.md](docs/cli-usage.md)
- **Status:** active

## DAS-DETERM — Generation is deterministic

Identical catalog input produces identical schemas and skill documentation, so a committed skill can be drift-checked.

- **Type:** constraint
- **Strength:** SHOULD
- **Refines:** DAS-ONECAT
- **Rationale:** Non-deterministic generated files make drift checks noisy and reviews unreadable.
- **Details:** [docs/development/skill-generation.md](docs/development/skill-generation.md)
- **Status:** active

## DAS-NOAUTH-01 — Not an authentication or authorization system

The library does not replace an application's own authentication or authorization; it enforces and forwards the host's trust decisions instead of making its own.

- **Type:** non-goal
- **Strength:** MUST NOT
- **Refines:** DAS-SAFE
- **Rationale:** Substituting its own identity model would silently bypass the authorization the application already relies on.
- **Details:** [docs/development/core-catalog.md](docs/development/core-catalog.md#non-goals-for-the-initial-release)
- **Status:** active

## DAS-NORPC-01 — Not a general remote procedure call transport

The library does not provide its own remote procedure call transport; MCP and the CLI are the only ways in.

- **Type:** non-goal
- **Strength:** MUST NOT
- **Rationale:** A bespoke transport would add a surface to secure and keep in sync with the catalog.
- **Details:** [docs/development/core-catalog.md](docs/development/core-catalog.md#non-goals-for-the-initial-release)

## DAS-NOLLM-01 — No LLM-generated skill content

Skill documentation is rendered only from what the developer wrote in the catalog; an LLM never authors it at build time.

- **Type:** non-goal
- **Strength:** MUST NOT
- **Refines:** DAS-DETERM
- **Rationale:** Model-written text would make generation non-deterministic and the committed skill impossible to drift-check.
- **Details:** [docs/development/skill-generation.md](docs/development/skill-generation.md#non-goals)
- **Status:** active

<!-- intent:obligations:begin -->
## Obligations

Generated by `Get-Intent.ps1 -Mode sync`; do not edit. Every active MUST and MUST NOT in this
scope at any depth, plus accepted exceptions declared here. Parent layers' obligations still apply.

| ID | Strength | Type | Statement | Defined in |
|---|---|---|---|---|
| DAS-ONECAT | MUST | constraint | MCP tools, CLI commands, schemas and skill files are all derived from the same `OperationCatalog`; no surface carries its own copy of an operation's definition. | this file |
| DAS-EXPLICIT | MUST | constraint | Only methods the owner annotates, or a satellite deliberately maps, enter the catalog; nothing is exposed by reflection over a whole type or hub. | this file |
| DAS-SAFE | MUST | policy | Authentication, authorization, validation and confirmation live in the common invocation pipeline, so every surface enforces them identically and a missing or insufficient credential or confirmation denies the call. | this file |
| DAS-PROTO | MUST | constraint | Protocol and machine-readable output (MCP stdout, structured CLI output) carries only that output; diagnostics and progress go to stderr. | this file |
| DAS-NOAUTH-01 | MUST NOT | non-goal | The library does not replace an application's own authentication or authorization; it enforces and forwards the host's trust decisions instead of making its own. | this file |
| DAS-NORPC-01 | MUST NOT | non-goal | The library does not provide its own remote procedure call transport; MCP and the CLI are the only ways in. | this file |
| DAS-NOLLM-01 | MUST NOT | non-goal | Skill documentation is rendered only from what the developer wrote in the catalog; an LLM never authors it at build time. | this file |
<!-- intent:obligations:end -->
