# .NET Agent Surface intent

- **Scope:** sommmen/dotnet-agent-surface
- **Inherits:** [organization](https://github.com/sommmen/stallions/blob/main/intent/organization/INTENT.md)@aa10821c
- **Status:** active

Strategic intent for this repository, loaded with the organization intent on every
evaluation. Feature intent lives in [`intent/features/`](intent/features/), one folder per
area in [`.github/areas.json`](.github/areas.json). Edit through the `strategic-intent` skill.

## DAS-ONECAT — One catalog, every surface

MCP tools, CLI commands, schemas and skill files are all derived from the same `OperationCatalog`; no surface carries its own copy of an operation's definition.

- **Strength:** MUST
- **Rationale:** Hand-maintained surfaces drift apart, which is the problem this library exists to remove.
- **Details:** [README.md](README.md#design-principles)
- **Status:** active

## DAS-EXPLICIT — Explicit exposure

Only methods the owner annotates, or a satellite deliberately maps, enter the catalog; nothing is exposed by reflection over a whole type or hub.

- **Strength:** MUST
- **Rationale:** Exposing an application to agents is a security decision that must never happen by accident.
- **Details:** [README.md](README.md#design-principles)
- **Status:** active

## DAS-SAFE — Safety is enforced once, in the shared invocation layer, and fails closed

Authentication, authorization, validation and confirmation live in the common invocation pipeline, so every surface enforces them identically and a missing or insufficient credential or confirmation denies the call.

- **Strength:** MUST
- **Refines:** ORG-OBS-02
- **Rationale:** A rule enforced per adapter is bypassed by the adapter that forgets it.
- **Details:** [docs/development/safety-and-security.md](docs/development/safety-and-security.md)
- **Status:** active

## DAS-PROTO — Protocol output is never polluted

Protocol and machine-readable output (MCP stdout, structured CLI output) carries only that output; diagnostics and progress go to stderr.

- **Strength:** MUST
- **Refines:** ORG-OBS-05
- **Rationale:** One stray log line on stdout corrupts the JSON-RPC stream or breaks the parser reading it.
- **Details:** [docs/development/mcp-adapter.md](docs/development/mcp-adapter.md)
- **Status:** active

## DAS-TOKEN — Agent-facing output is token-efficient

Generated CLIs follow AXI conventions: compact TOON by default, minimal default projections, explicit truncation and next-step guidance, with a stable JSON mode for programs.

- **Strength:** SHOULD
- **Refines:** ORG-FRUGAL, ORG-OOB-02
- **Rationale:** Agent context is a shared budget, and output an agent cannot act on is waste.
- **Details:** [docs/cli-usage.md](docs/cli-usage.md)
- **Status:** active

## DAS-DETERM — Generation is deterministic

Identical catalog input produces identical schemas and skill documentation, so a committed skill can be drift-checked.

- **Strength:** SHOULD
- **Refines:** DAS-ONECAT
- **Rationale:** Non-deterministic generated files make drift checks noisy and reviews unreadable.
- **Details:** [docs/development/skill-generation.md](docs/development/skill-generation.md)
- **Status:** active
