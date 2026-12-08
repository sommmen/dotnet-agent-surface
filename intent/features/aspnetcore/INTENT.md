# ASP.NET Core intent

- **Scope:** aspnetcore — API Explorer discovery (`src/DotNetAgentSurface.AspNetCore`, its tests, `docs/aspnetcore.md`)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-ASP-01 — Protected endpoints are denied until trust is established

Endpoints that require authorization are cataloged but denied on invocation until a trusted invocation-context principal is available.

- **Strength:** MUST
- **Refines:** DAS-SAFE
- **Rationale:** Exposing a protected endpoint to agents without a verified caller would bypass the application's own authorization.
- **Details:** [README.md](../../../README.md#limitations)

## DAS-ASP-02 — Invocation is in-process

Operations invoke the mapped endpoint in-process and never start a Kestrel listener to do so.

- **Strength:** SHOULD
- **Refines:** ORG-OOB-01
- **Rationale:** A CLI or MCP call should not open a network port or require a running server.
- **Details:** [docs/aspnetcore.md](../../../docs/aspnetcore.md)