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
| `publish-cap-message` | `Confirm` | `AddCapPublishOperation` | Publishes `payload` (any JSON) to topic `name`, with optional `headers`, `callbackName` and `delaySeconds`. Returns the topic, the CAP message id and, for a delayed message, when it is due. |
| `run-cap-consumer-<topic>` | `Confirm` | `AddCapConsumerOperations` | One typed operation per `[CapSubscribe]` topic. Inputs: `payload` (required when the handler takes a payload; the handler's payload type, wrapped in a `payload` property) and optional `headers`. |
| `list-cap-consumers` | `Safe` | `AddCapConsumerRunnerOperations` | Lists every consumer CAP knows about: topic (including `CapOptions.TopicNamePrefix`), group, class, method and payload type. |
| `run-cap-consumer` | `Confirm` | `AddCapConsumerRunnerOperations` | Runs the consumer matching `topic` (wildcards `*` and `#` included), with optional `payload`, `headers` and `group`. Without `group`, a topic consumed in more than one group is a usage error that lists the groups. When `CapOptions.TopicNamePrefix` is set, `topic` may be given with or without it (`orders.created` and `dev.orders.created` run the same consumer). |

Confirmation is enforced like every other operation: add `DangerousOperationConfirmationPolicy` to the invoker and pass
`--confirm` on the CLI. Both the publisher and the handlers have side effects, so neither defaults to `Safe`.

`CapPublishOperationOptions` renames the operation, changes its category and safety level, and takes an
`AllowedTopics` predicate; a topic it rejects is refused before anything is published. Pass an `ICapPublisher` to
`AddCapPublishOperation` to use a fixed instance instead of resolving one per call.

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

The unit tests run a real `AddCap` container with `DotNetCore.CAP.InMemoryStorage` and `Savorboard.CAP.InMemoryMessageQueue`.
`DotNetAgentSurface.Cap.RabbitMq.Tests.Integration` publishes through a real RabbitMQ broker and is skipped unless
`DOTNETAGENTSURFACE_CAP_RABBITMQ_URI` holds an AMQP URI. It uses a dedicated exchange (`dotnet-agent-surface.e2e`) and a
unique group and topic per run. Its subscriber queue is non-durable, auto-deleted and carries a 60 second message TTL, so it removes itself from a shared broker when the run ends. The test publishes until the subscriber has received the message, because CAP binds its queue asynchronously after start and drops messages published before that.
