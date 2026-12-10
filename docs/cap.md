# CAP

`DotNetAgentSurface.Cap` exposes an application that uses [DotNetCore.CAP](https://github.com/dotnetcore/CAP) through
the operation catalog, so MCP, the CLI and generated skills can reach it:

- **Publish** a message to a topic through `ICapPublisher`, using CAP's configured outbox storage and transport.
- **Run a consumer directly**: a `[CapSubscribe]` method is invoked in-process with a caller-supplied payload. The
  broker and storage are not involved, so an agent can exercise or debug a handler on demand.

The package targets `net10.0` and depends on `DotNetCore.CAP` 10.0.0 or later (CAP has no `netstandard2.0` target, and
10.0.0 is the first line whose subscribe invoker this package can drive).

```powershell
dotnet add package DotNetAgentSurface.Cap --prerelease
```

## Composition

```csharp
services.AddCap(options =>
{
    options.UseInMemoryStorage();
    options.UseInMemoryMessageQueue();
});
services.AddTransient<ICapSubscribe, OrderSubscriber>();

var catalog = new OperationCatalogBuilder()
    .AddCapPublishOperation()
    .AddCapConsumerOperations([typeof(OrderSubscriber).Assembly])
    .AddCapConsumerRunnerOperations()
    .Build();
```

The catalog is built without a CAP container. `ICapPublisher`, `ISubscribeInvoker` and `IConsumerServiceSelector` are
resolved from the invocation's service provider when an operation runs, so skill generation works offline. Without
`services.AddCap(...)` an invocation fails with a message that says so.

## Operations

| Operation | Safety | Registered by | What it does |
| --- | --- | --- | --- |
| `publish-cap-message` | `Confirm` | `AddCapPublishOperation` | Publishes `payload` (any JSON) to topic `name`, with optional `headers`, `callbackName` and `delaySeconds`. Returns `CapPublishResult`: `Name`, `Topic` (with `CapOptions.TopicNamePrefix`), `MessageId`, `Status`, `Error` and, for a delayed message, `DelayedUntil`. With the [publisher runtime](#publisher-runtime) it waits for the real send outcome. |
| `run-cap-consumer-<topic>` | `Confirm` | `AddCapConsumerOperations` | One typed operation per `[CapSubscribe]` topic. Inputs: `payload` (required when the handler takes a payload; the handler's payload type, wrapped in a `payload` property) and optional `headers`. |
| `list-cap-consumers` | `Safe` | `AddCapConsumerRunnerOperations` | Lists every consumer CAP knows about: topic (including `CapOptions.TopicNamePrefix`), group, class, method and payload type. |
| `run-cap-consumer` | `Confirm` | `AddCapConsumerRunnerOperations` | Runs the consumer matching `topic` (wildcards `*` and `#` included), with optional `payload`, `headers` and `group`. Without `group`, a topic consumed in more than one group is a usage error that lists the groups. When `CapOptions.TopicNamePrefix` is set, `topic` may be given with or without it (`orders.created` and `dev.orders.created` run the same consumer). |

Confirmation is enforced like every other operation: add `DangerousOperationConfirmationPolicy` to the invoker and pass
`--confirm` on the CLI. Both the publisher and the handlers have side effects, so neither defaults to `Safe`.

`CapPublishOperationOptions` renames the operation, changes its category and safety level, and takes an
`AllowedTopics` predicate; a topic it rejects is refused before anything is published. Pass an `ICapPublisher` to
`AddCapPublishOperation` to use a fixed instance instead of resolving one per call. `SendTimeout` (default 10 seconds)
bounds how long the operation waits for the send to be confirmed:

```csharp
.AddCapPublishOperation(o => { o.OperationName = "publish"; o.Category = "cap"; o.AllowedTopics = IsAllowedTopic; o.SendTimeout = TimeSpan.FromSeconds(10); })
```

## Publisher runtime

CAP sends a stored message through its dispatcher, which only CAP's bootstrapper (a hosted service) starts. A CLI host
that never starts its hosted services therefore stores every message and exits; another instance's retry processor sends
it minutes later, and a broken broker connection goes unnoticed. `AddAgentSurfaceCapPublisher` fixes that for such hosts:

```csharp
builder.Services.AddCap(options => { /* storage, transport, TopicNamePrefix */ });
builder.Services.AddAgentSurfaceCapPublisher(o => { o.Enabled = true; o.DisabledReason = null; o.FlushTimeout = TimeSpan.FromSeconds(5); });
```

Call it after `AddCap`; before it, it throws. It decorates CAP's own `IDispatcher`, `IMessageSender` and `ICapPublisher`
registrations. The first publish starts CAP's dispatcher only. The consumer register, `CapProcessingServer` and the retry
processors are never started, so no subscriber runs in the process. In a web host where the bootstrapper does run,
the dispatcher is started once and stops with the host as before.

`publish-cap-message` then reports what really happened:

| Outcome | Status / result | Exit code |
| --- | --- | --- |
| Transport confirmed the send | `Sent` | 0 |
| `delaySeconds` given | `Scheduled`, with `DelayedUntil` | 0 |
| Transport failed (after CAP's inline retries) | error `CAP message <id> to '<topic>' failed: <first line of the reason>`; the stored row is `Failed` | 1 |
| No outcome within `SendTimeout` | error `... was stored, not confirmed sent within 10s.` If CAP already marked the row failed, the stored reason is reported as a failure instead | 1 |
| Runtime disabled | error `The CAP publisher is disabled: <DisabledReason>`; nothing is stored | 1 |
| No runtime, CAP not started | error `... was stored, not confirmed sent: CAP is not started ...` | 1 |
| No runtime, CAP started by its bootstrapper | `Stored` (CAP sends it in the background) | 0 |

The broker connection is opened on the first send, so a wrong password (`ACCESS_REFUSED`) or a missing vhost
(`NOT_ALLOWED`) fails the publish. CAP retries a failed send up to `min(FailedRetryCount, 3)` times inline. When those
attempts outlast `SendTimeout`, the operation reports "stored, not confirmed sent" unless the row already says `Failed`.

### Side-effect events

The runtime also registers an `IOperationInvocationFilter` that reports every message an operation published through
`ICapPublisher`, in any operation and not only `publish-cap-message`. The report is attached to the result's `SideEffects` under
`events` as a `CapPublishEvents` (`Published` for `Sent`/`Scheduled`, `Failed`, and `Pending` for `Stored`/`Skipped`). The CLI
prints it on stdout next to the result (see [side-effect blocks](cli-usage.md#side-effect-blocks)):

```text
$ app place-order
orderId: 7
events:
  Published[1]{MessageId,Topic,Status,Error,DelayedUntil}:
    "7973452168944967681",dev.orders.created,Sent,null,null
  Failed[0]:
  Pending[0]:
```

A failed send is listed under `Failed` with its reason, but it does not fail an arbitrary operation; only
`publish-cap-message` fails on its own message. `Pending` lists messages that were stored but not sent:

- `Stored`: a message published in a CAP transaction that was rolled back or never committed. Or a send not confirmed
  within `FlushTimeout`, reported with `stored, not confirmed sent`.
- `Skipped`: a message published while the runtime is disabled. It was not stored or sent; `DisabledReason` is its
  `Error`.

`ICapPublishOutcomeTracker` exposes the same data (`Snapshot`, `WaitForOutcomeAsync`, `FlushAsync`) for code outside an
operation.

### Disabling and the exit flush

With `Enabled = false`, a publish through `ICapPublisher` never reaches CAP's storage: nothing is stored, so no deployed
CAP instance sharing that storage (retry processor or delayed-message scheduler) can send it later. Each publish is
reported as `Skipped` with `DisabledReason` and the topic including `TopicNamePrefix`. Nothing throws, except
`publish-cap-message`, which fails with the reason. Use this when the CLI must not emit events, for example because the
broker is unreachable from where it runs.

To detect an unreachable broker without waiting for a send to fail, set `ProbeEndpoint` (for example
`new DnsEndPoint("rabbitmq.example", 5672)`). Before the first publish, the runtime opens one TCP connection to it,
bounded by `ProbeTimeout` (default 2 seconds). When that fails, the runtime behaves as disabled for the rest of the
process: nothing is stored or sent, and each publish is `Skipped`, its reason being `DisabledReason` when set or else the
probe failure (for example `the broker at 127.0.0.1:5999 is unreachable: ...`). The TCP probe checks only that the port
accepts connections.

To catch wrong credentials or a missing virtual host before sending, add the optional `DotNetAgentSurface.Cap.RabbitMq`
package and call `options.UseRabbitMqProbe(new Uri("amqp://user:password@host:5672/vhost"))` (or pass a `ConnectionFactory`).
It sets `ProbeAsync`, which runs after the TCP probe (or alone without a `ProbeEndpoint`), opens one real AMQP connection
(handshake, authentication, virtual host) and closes it. The whole probe is bounded by `ProbeTimeout`; a failure, a hang or an
exception disables the runtime exactly like an unreachable port, with a one-line reason such as `the broker at host:5672
refused the credentials` or `... refused virtual host 'vhost' (it does not exist or the user may not use it)`. The reason never
contains the user, the password or the URI. `ProbeAsync` is a plain `Func<CancellationToken, Task<string?>>`, so another
broker can supply its own probe without the RabbitMQ package.

### Matching the real application's consumer groups

A CLI's `list-cap-consumers` and `run-cap-consumer` derive consumer groups from CAP's `DefaultGroupName`, which CAP builds
from the entry assembly of the *running process*, so a CLI would report `cap.queue.<cli-name>` instead of the real
application's group. `services.ConfigureAgentSurfaceCapApplication("Contoso.Orders")` makes the default group
`cap.queue.contoso.orders` (CAP's own convention), and `ConfigureAgentSurfaceCapApplication("Contoso.Orders", "orders-workers")`
sets the group name explicitly. It is a post-configuration, so it wins over whatever `AddCap` computed, in any call order.
`TopicNamePrefix`, `GroupNamePrefix` and `Version` stay whatever the CAP options say, so set them to the real application's
values as well.

`FlushTimeout` (default 5 seconds) bounds every wait the runtime adds. After each operation it waits that long for the
operation's in-flight sends before attaching the report. When the host is disposed, it waits that long once more and
then stops the dispatcher. A delayed message still queued in memory is then reset to `Delayed` in storage for another
instance. CAP's transport call takes no cancellation token, so a hung send is abandoned, not awaited. A process
therefore never spends more than `SendTimeout` plus twice `FlushTimeout` on CAP, even with a hung broker.

`IConsumerRegister.IsHealthy()` is not a useful signal in such a host: CAP's register starts out healthy and only turns
unhealthy on broker errors after it is started, which the runtime never does. Rely on the publish status instead.

## Direct runs

The typed `run-cap-consumer-<topic>` input wraps the handler's payload in a `payload` property; it is not the payload
itself. For a handler `OnOrderCreated(OrderCreated order, [FromCap] CapHeader header)` the input is:

```json
{"payload":{"orderId":7},"headers":{"x-tenant":"a"}}
```

Leaving out `payload` is reported as a usage error. The generic `run-cap-consumer` takes the same `payload` and `headers`
next to a `topic`. The payload JSON is deserialized with `CapOptions.JsonSerializerOptions`, which is case-sensitive by
default: set `PropertyNameCaseInsensitive = true` or match the handler type's property casing exactly.

A direct run uses CAP's own `ISubscribeInvoker`, so the handler is resolved in a fresh DI scope, `CapHeader` and
`CancellationToken` parameters are bound, and any registered `ISubscribeFilter` runs. It differs from a real delivery:

- Nothing goes through the broker or CAP storage: no retries, no received-message record, no group fan-out.
- A callback is never published. The result reports the `CallbackName` and the response headers the handler added.
- The message carries a synthetic id (`agent-<guid>`), the topic as its name, and the group CAP would use. A header you
  supply, for example `cap-msg-id`, is kept.
- The payload is serialized with `CapOptions.JsonSerializerOptions` before CAP deserializes it, so the application's own
  naming policy applies. The reported topic includes `CapOptions.TopicNamePrefix`.

## Discovery

`AddCapConsumerOperations` scans the given assemblies by reflection at catalog build time. It follows CAP's own rules:
concrete classes implementing `ICapSubscribe` (and, with `IncludeControllers`, public `*Controller` classes), every
method with one or more `[CapSubscribe]` attributes (one operation per topic), and a class-level attribute as a prefix
for `isPartial: true` method attributes (`billing` + `invoice.paid` gives `billing.invoice.paid`).

- The payload is the single parameter that is not `[FromCap]`, a `CapHeader` or a `CancellationToken`. A handler without
  one gets no `payload` input. A handler with several is skipped.
- Operation names are `run-cap-consumer-` plus the kebab-cased topic. When two consumers share a topic, the later one
  gets the consumer type name appended.
- A wildcard topic has no literal name, so it is skipped; reach it through `run-cap-consumer`.
- Consumers registered only through a DI factory are not found by reflection; `list-cap-consumers` and
  `run-cap-consumer` use CAP's own selector and do find them.

`CapConsumerRegistrationOptions` offers `Category`, `SafetyLevel`, `NameFactory`, `Enrich`, `Exclude`,
`IncludeControllers` and `StrictValidation` (which throws instead of skipping). `DiscoveryReports` lists every
registered and skipped consumer with the reason. A `Dangerous` default cannot be lowered by `Enrich`.

Reflection-based discovery is not supported in trimmed or NativeAOT applications.

## Testing

The unit tests run a real `AddCap` container with `DotNetCore.CAP.InMemoryStorage` and `Savorboard.CAP.InMemoryMessageQueue`;
the publisher-runtime tests replace its transport with recording, failing and hanging fakes, because the in-memory queue
fails a send when no consumer was started. The RabbitMQ suite also checks that the publisher runtime reports `Sent`, and
that a wrong password (`ACCESS_REFUSED`) or a missing vhost fails the publish.
`DotNetAgentSurface.Cap.RabbitMq.Tests.Integration` publishes through a real RabbitMQ broker and is skipped unless
`DOTNETAGENTSURFACE_CAP_RABBITMQ_URI` holds an AMQP URI. It uses a dedicated exchange (`dotnet-agent-surface.e2e`) and a
unique group and topic per run. Its subscriber queue is non-durable, auto-deleted and carries a 60 second message TTL, so it removes itself from a shared broker when the run ends. The test publishes until the subscriber has received the message, because CAP binds its queue asynchronously after start and drops messages published before that.
