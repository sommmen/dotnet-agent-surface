# MCP intent

- **Scope:** mcp — MCP stdio adapter over the MCP C# SDK (`src/DotNetAgentSurface.Mcp`)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-MCP-01 — Tools mirror the catalog faithfully

MCP tools preserve catalog names, descriptions, input schemas, required and default parameter behavior, structured errors and cancellation.

- **Strength:** SHOULD
- **Refines:** DAS-ONECAT
- **Rationale:** An adapter that rewrites the contract reintroduces the drift the catalog removes.
- **Details:** [docs/development/mcp-adapter.md](../../../docs/development/mcp-adapter.md)

## DAS-MCP-02 — Credentials come only from the transport

The adapter forwards the transport-authenticated principal to the invocation pipeline and never treats tool arguments or request `_meta` as credentials.

- **Strength:** MUST
- **Refines:** DAS-SAFE
- **Rationale:** Anything the caller can type into a tool call can be forged by that caller.
- **Details:** [docs/development/safety-and-security.md](../../../docs/development/safety-and-security.md)

## DAS-MCP-03 — Hosted outside GUI processes

The MCP server runs as a separate executable or an easily composed host library rather than inside a WinForms or WPF process.

- **Strength:** SHOULD
- **Refines:** DAS-PROTO
- **Rationale:** GUI output and protocol traffic must not share a process's standard streams.
- **Details:** [docs/development/mcp-adapter.md](../../../docs/development/mcp-adapter.md)
- **Status:** proposed