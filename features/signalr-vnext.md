# SignalR integration

## Status: delivered

This document defines the initial SignalR satellite. The package exposes a
small, stable set of server-to-client send operations backed by a registered
`IHubContext<THub>`. It deliberately does not reflect Hub methods into agent
operations.

## Problem and goals

A SignalR Hub is a connection-scoped RPC endpoint. Its methods run within the
SignalR pipeline, where a caller connection, its user principal, and Hub
lifetime services are available. An agent-surface invocation is different: it
has no SignalR connection and, when authenticated, carries the agent caller's
trusted invocation principal rather than the principal of a target Hub client.

Reflecting Hub methods would blur those two caller identities, require a
connection and argument-discovery model that SignalR does not provide, and
suggest that a Hub method can be safely invoked outside its pipeline. The
useful server-side integration point is instead `IHubContext<THub>`, which
supports deliberate server-to-client messages without a Hub instance.

Goals:

- expose deterministic, kebab-case operations for sending a named client
  method to all clients, one group, one user, or one connection;
- register operations from a supplied `IHubContext<THub>` without inspecting
  connected clients, Hub methods, or application routes at catalog-build time;
- preserve arbitrary JSON message arguments as `JsonElement` values until the
  configured SignalR protocol serializes them;
- make outbound sends visibly confirmation-gated by default, while allowing a
  host to choose its own category and safety metadata;
- use the existing catalog, invocation-policy, CLI, MCP, and skill-generation
  surfaces without adding a parallel transport or authorization mechanism.

Non-goals: discovering Hub methods, invoking Hub methods from an agent,
listing connections/users/groups, tracking group membership, inferring client
method schemas, or providing message durability/retry semantics. SignalR does
not expose global connection or group enumeration through `IHubContext`; an
application that needs those concepts must maintain its own registry and expose
an explicit operation for it.

## Stable send operations

`AddSignalRSendOperations<THub>(...)` registers these four operations:

```text
send-signalr-all     --method-name ReceiveAlert --arguments '[{"text":"Maintenance begins soon"}]'
send-signalr-group   --group-name operators --method-name ReceiveAlert --arguments '[{"text":"Maintenance begins soon"}]'
send-signalr-user    --user-id alice --method-name ReceiveAlert --arguments '[{"text":"Maintenance begins soon"}]'
send-signalr-client  --connection-id abc123 --method-name ReceiveAlert --arguments '[{"text":"Maintenance begins soon"}]'
```

Each operation accepts a non-empty client method name and a JSON array of
arguments. The target-specific operations additionally accept their required
target identifier. The implementation forwards the arguments through the
matching `IHubClients` proxy's `SendCoreAsync` call. A successful call means
SignalR accepted the message for its configured delivery pipeline; it does not
acknowledge that a client received or processed it.

Every send returns a target-specific result record containing the target,
method name, argument count, and the UTC timestamp at which SignalR accepted
the send request. Results intentionally contain no connection inventory or
client response data.

The registration shape is:

```csharp
catalogBuilder.AddSignalRSendOperations<NotificationsHub>(hubContext, options =>
{
    options.Category = "Notifications";
    options.SendSafetyLevel = AgentSafetyLevel.Confirm;
});
```

The default category is `SignalR` and the default safety level is `Confirm`.
The satellite does not assume which messages are harmless: broadcasting,
targeting a group, targeting a user, and targeting a connection can all have
externally visible effects.

## Authorization and safety boundary

SignalR authorization attributes protect Hub connections and Hub-method
invocations. The send operations use `IHubContext<THub>` and do not invoke a
Hub method, so Hub-level or method-level `[Authorize]` metadata is not
consulted by SignalR for these server-originated sends. This is intentional,
but must be explicit to hosts: authorization of an agent request belongs at
the agent-surface invocation boundary, not to the recipient Hub pipeline.

The satellite adds no SignalR-specific authorization policy in this first
version. Hosts can attach existing `IOperationInvocationPolicy` implementations
to their invoker to authenticate and authorize the trusted agent caller before
an operation runs. In particular, the agent caller's principal must never be
confused with a SignalR recipient's `HubCallerContext.User`.

`AgentSafetyLevel` is catalog metadata, not enforcement by itself. A host that
registers sends with `Confirm` or `Dangerous` must configure a confirmation
policy implementing `IConfirmationEnforcingPolicy`; otherwise invocation fails
with the existing missing-policy diagnostic rather than silently sending an
unconfirmed message. The package therefore supplies safe metadata and relies
on the shared policy pipeline for enforcement.

## Host composition

A normal ASP.NET Core host registers SignalR and maps the application's Hub as
usual. It then obtains the typed hub context from dependency injection while
building the agent catalog:

```csharp
builder.Services.AddSignalR();

var app = builder.Build();
app.MapHub<NotificationsHub>("/notifications");

var catalog = new OperationCatalogBuilder()
    .AddSignalRSendOperations(
        app.Services.GetRequiredService<IHubContext<NotificationsHub>>())
    .Build();
```

The send catalog can be composed with attributed services, ApiExplorer
operations, Hangfire operations, and the CLI/MCP adapters. The host owns the
lifetime of the `IHubContext<THub>`, chooses confirmation and authorization
policies, and decides which catalog surfaces are exposed.

## Delivery status

1. **SR-1 — stable server-to-client send operations** (delivered): `DotNetAgentSurface.SignalR`'s
   `AddSignalRSendOperations<THub>(...)` registers `send-signalr-all`,
   `send-signalr-group`, `send-signalr-user`, and `send-signalr-client` against
   a supplied `IHubContext<THub>`. Target-identifier and method-name validation
   run before the `IHubClients` target selector is resolved, so a request that
   fails validation never causes a SignalR routing side effect.
2. **SR-2 — focused catalog and invocation tests** (delivered):
   `DotNetAgentSurface.SignalR.Tests.Unit` covers catalog registration, operation
   metadata, target routing, method/argument forwarding, validation, result
   shape, cancellation, and option overrides (11/11 tests passing).
3. **SR-3 — hosted SignalR sample and usage documentation** (delivered): the
   the `signalr` command of `DotNetAgentSurface.Samples` maps a Hub and composes the send
   catalog from a typed `IHubContext<THub>`, documented in
   [`samples/README.md`](../samples/README.md).

## Client-to-server hub calls

`AddSignalRClientHub(hubName, url, hub => ...)` lets a host opt in, method by
method, to calling its own hub through a real SignalR client connection. This
is the opposite direction to the send operations above and does **not** reverse
the "no Hub reflection" rule: nothing is discovered, and a hub method becomes an
operation only when the host registers it.

```csharp
catalog.AddSignalRClientHub("management", new Uri("http://localhost:5000/hubs/management"), hub =>
{
    hub.Options.ConfigureConnection = (connection, services) =>
        connection.AccessTokenProvider = () => tokens.GetAsync();   // host-owned credential
    hub.Invoke<GetOrdersRequest, GetOrdersResult>("GetOrders", method =>
    {
        method.SafetyLevel = AgentSafetyLevel.Safe;
        method.CaptureCallerEvent("OrdersProgress");
    });
    hub.Stream<WatchRequest, OrderChange>("WatchOrders", method => method.MaxItems = 50);
});
```

Each registered method becomes `signalr-{hub}-{method}` (kebab-case; override
with `OperationName`). Hub names, URL, method names and credentials are fixed at
registration; the operation's inputs are only the method arguments.

- **Real pipeline.** Every call opens one `HubConnection`, so authentication,
  `[Authorize]`, hub filters and `OnConnectedAsync`/`OnDisconnectedAsync` run as
  for any client. The library fabricates no identity and bypasses nothing; the
  host supplies credentials in `ConfigureConnection`. A 401/403 becomes an
  `OperationException` ("rejected the credentials or the caller is not authorized").
- **Endpoint safety.** The URL must be loopback `http`/`https` unless
  `AllowNonLoopbackEndpoint` is set (then `https` is required); embedded URL
  credentials are rejected; redirects and cross-origin requests are refused, so a
  credential is never sent elsewhere.
- **Results.** `SignalRClientInvocationResult<T>` carries the return value and any
  caller events listed with `CaptureCallerEvent` (at most `MaxCapturedEvents`,
  `EventsTruncated` set on overflow). `Stream` returns
  `SignalRClientStreamResult<T>` ending at completion, `MaxItems` or the timeout.
  Use `object` for a hub method that returns nothing.
- **Configuration errors.** An invalid hub name, an unsafe URL, an invalid option or a hub with no methods throws `AgentSurfaceConfigurationException` (an `ArgumentException`) from `AddSignalRClientHub` at registration, never from an operation; `AgentSurfaceCliHost` reports it as a one-line usage error (exit 2). The overload that takes `Func<IServiceProvider, Uri>` resolves and validates the URL when the operation runs, so building the catalog (for example for `--help`) never fails on it. A connection failure names its category (connection refused, host name could not be resolved, TLS handshake failed, connection timed out) and never the URL.
- **Caller events.** `CaptureCallerEvent(name)` keeps the raw arguments; `CaptureCallerEvent<T>(name)` keeps only the members of `T`; `CaptureCallerEvent(name, argumentCount, project)` maps the raw arguments through a projection (return `null` to drop the event). A payload that does not fit, or a projection that throws, drops that event and never fails the call.
- **Bounds and cleanup.** Connecting and the call share one timeout (default
  30 s, per hub or method); caller cancellation and the timeout both cancel the
  call, and the connection is always stopped and disposed.
- **Safety.** Operations default to `Confirm`; a read-only method can be marked
  `Safe`. Long-lived subscriptions are out of scope: a stream is collected within
  its limits and then closed.
- **Connection-scoped hub methods.** Each call opens its own `HubConnection` and
  closes it afterwards, so a method whose meaning depends on the connection (group
  subscribe and unsubscribe, cancel by request id, a subscription that outlives one
  call) cannot work from a one-shot CLI. Those need a long-running process that keeps
  the connection open between calls. The resident `serve` mode described in
  [docs/cli-usage.md](../docs/cli-usage.md#one-process-for-many-calls) runs from a
  snapshot so it never locks the build output, but it still opens one connection per
  call; session-bound connection reuse remains tracked in
  [#191](https://github.com/sommmen/dotnet-agent-surface/issues/191).


