# SignalR intent

- **Scope:** signalr — server-to-client send operations (`src/DotNetAgentSurface.SignalR`, `tests/DotNetAgentSurface.SignalR*`)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-SIG-01 — Send through IHubContext, never reflect Hub methods

The satellite exposes a small fixed set of server-to-client send operations backed by `IHubContext<THub>` and does not turn Hub methods into operations.

- **Strength:** MUST
- **Refines:** DAS-EXPLICIT
- **Rationale:** Hub methods run in a connection-scoped pipeline an agent invocation does not have, so reflecting them would blur caller identities.
- **Details:** [features/signalr-vnext.md](../../../features/signalr-vnext.md)

## DAS-SIG-02 — Report only what is known

Send operations report SignalR's acceptance of the send, claim no client acknowledgement or delivery, and do not override host authorization.

- **Strength:** SHOULD
- **Refines:** DAS-SAFE, ORG-OBS-02
- **Rationale:** An agent must not mistake an accepted send for a confirmed delivery.
- **Details:** [samples/README.md](../../../samples/README.md)