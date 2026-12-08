# Hosting intent

- **Scope:** hosting — `AgentSurfaceApplication` (`src/DotNetAgentSurface.Hosting`, its tests)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-HOST-01 — One executable, one composition

A single `AgentSurfaceApplication` composition serves MCP and CLI from the same catalog, with no arguments starting the MCP server and `cli` running commands.

- **Strength:** SHOULD
- **Refines:** DAS-ONECAT, ORG-OOB-01
- **Rationale:** One composition root gives both surfaces the same services and policies and keeps the quickstart short.
- **Details:** [README.md](../../../README.md#quickstart)

## DAS-HOST-02 — Policies apply to every surface the host serves

Invocation policies registered on the host, such as dangerous-operation confirmation, gate MCP and CLI calls alike.

- **Strength:** SHOULD
- **Refines:** DAS-SAFE
- **Rationale:** The host is where both surfaces meet, so it is the place to guarantee they are equally protected.
- **Details:** [docs/development/operation-confirmation.md](../../../docs/development/operation-confirmation.md)