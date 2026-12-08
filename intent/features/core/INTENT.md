# Core intent

- **Scope:** core — operation catalog, invocation pipeline, schema generation (`src/DotNetAgentSurface.Core`, its tests, `docs/xml-descriptions.md`)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-CORE-01 — Reject ambiguous operations at catalog creation

Ambiguous or unsupported operation signatures fail when the catalog is built, not when an agent first invokes them.

- **Strength:** SHOULD
- **Refines:** DAS-EXPLICIT, ORG-OBS-02
- **Rationale:** A bad operation should surface to the developer immediately instead of to an agent at runtime.
- **Details:** [docs/development/safety-and-security.md](../../../docs/development/safety-and-security.md)

## DAS-CORE-02 — Agent-friendly contracts

Operations prefer simple DTOs and JSON-compatible values, so schemas stay small and stable across surfaces.

- **Strength:** SHOULD
- **Refines:** DAS-ONECAT
- **Rationale:** Types that map cleanly to JSON schema produce the same contract on every surface.
- **Details:** [README.md](../../../README.md#design-principles)

## DAS-CORE-03 — Descriptions come from the code, not a second copy

Operation descriptions can be taken from XML documentation comments so they are written once.

- **Strength:** ASPIRE
- **Refines:** DAS-ONECAT
- **Rationale:** A description repeated in an attribute is a second source of truth that drifts.
- **Details:** [docs/xml-descriptions.md](../../../docs/xml-descriptions.md)
- **Status:** proposed