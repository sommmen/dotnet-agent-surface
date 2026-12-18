# Changelog

This changelog exists so a consumer upgrading across many preview versions in
one jump (as happened in [issue #28](https://github.com/sommmen/dotnet-agent-surface/issues/28),
which upgraded 11 versions from `0.1.14-preview` to `0.1.25-preview`) has one
place to read what changed and, in particular, what broke — instead of having
to read every PR body individually.

Versions are the `NuGetPackageVersion` computed by
[Nerdbank.GitVersioning](https://github.com/dotnet/Nerdbank.GitVersioning)
from [`version.json`](version.json) and git height; they are stamped on every
push to `main` (see [`.github/workflows/publish.yml`](.github/workflows/publish.yml)).
Only versions with a breaking change, a notable addition, or a deprecation are
listed. Each entry links the pull request(s) that shipped it.

> **Package availability:** every push to `main` publishes a preview to both
> NuGet.org (trusted publishing) and GitHub Packages, so
> `dotnet add package DotNetAgentSurface.Mcp --prerelease` works with no extra
> feed. There is no public badge/version-discovery surface yet
> ([issue #28](https://github.com/sommmen/dotnet-agent-surface/issues/28)).

## Versioning and breaking changes before 1.0

Every version is a `0.x` preview. Until 1.0 the public API may change between
any two previews, and nothing is deprecated first: a change can break the
build or the behaviour of a consumer. Consumers should pin an exact version
(not a floating `0.*` or `*-preview*` range) and read this changelog before
bumping. Breaking changes are always listed under a **Breaking changes**
heading with the migration step. From 1.0 onward the project follows semantic
versioning and removals go through a deprecation cycle.

## Unreleased

### Added (DotNetAgentSurface.SignalR, DotNetAgentSurface.Hosting)

- Opt-in per-hub connection reuse in a resident serve process: `SignalRClientHubOptions.ReuseConnectionInSession` keeps one `HubConnection` per hub for the whole `AgentSurfaceCliHost.ServeAsync` session (JSON lines and MCP), so connection-scoped hub methods such as a group subscribe followed by an unsubscribe see the same `Context.ConnectionId`. It is replaced when it breaks or the URL or credential changes and closed when the session ends. A call with a per-call credential keeps using its own short-lived connection unless `KeepCredentialedConnection` is set. One-shot hosts are unchanged. `OperationInvocationContext.Session` (`IOperationSession`) is the new session-lifetime state a resident host provides. See [docs/cli-usage.md](docs/cli-usage.md).

### Changed (licensing)

- **Breaking for consumers who rely on the MIT licence:** the source is now licensed under Apache-2.0 (`LICENSE`), and the official binaries (the NuGet packages) are covered by the Open Source Maintenance Fee EULA (`OSMFEULA.txt`). Every package now declares `PackageLicenseFile` `OSMFEULA.txt` instead of the MIT `PackageLicenseExpression`, and packs both files. Review the EULA before updating.

### Added (samples)

- `das-samples cap` (publish a CAP message, list and run consumers in-process, no broker) and `das-samples cap-rabbitmq-probe` (the `DotNetAgentSurface.Cap.RabbitMq` AMQP probe) demonstrate the two CAP packages. See [samples/README.md](samples/README.md).

### Changed (CI)

- The `build-and-test` job runs on `windows-latest` and `ubuntu-latest`, and both feed the `ci` rollup.
### Fixed (DotNetAgentSurface.Hangfire)

- Workflow-test runs now install the console context of the Hangfire.Console assembly the job is compiled against. Before, the library always installed `Hangfire.Console`, so a job built against the `IdentityStream.Hangfire.Console` fork, with Hangfire.Console 1.4.3 also in the output, threw `InvalidCastException` on every `WriteLine` or progress call. The assembly is now chosen from the job type's and its base types' references, preferring `IdentityStream.Hangfire.Console`. `HangfireWorkflowTestRegistrationOptions.ConsoleAssemblyName` lets the host choose it explicitly. The fork 2.0.0 uses the same storage layout, so progress capture works with it too. When no compatible assembly is found, no console context is installed and the job's console calls do nothing.

### Changed (DotNetAgentSurface.Hangfire)

- A `MethodSelector` can now pick any public, `Task`- or `ValueTask`-returning instance method, not only `Execute`/`ExecuteAsync`. Its parameters must be a `CancellationToken` plus at most one options parameter, in either order, for example `Run(CancellationToken, TOptions?)`. This applies to the workflow-test registrations and the enqueue registrations, and both pass the arguments in the declared order. Without a selector, discovery still considers only `Execute`/`ExecuteAsync`.

### Added (DotNetAgentSurface.Hangfire)

- `RegisterRecurringJobRuns(services, registerRecurringJobs, configure)` runs the host's own recurring-job registration code against a recording `IRecurringJobManager`. It registers one in-process workflow-test operation per recurring job, which runs the job with its preset arguments and substitutes `PerformContext`, `IJobCancellationToken` and `CancellationToken`. Operation names are the kebab-cased recurring job ids, and the default category is `Hangfire recurring jobs`. See [docs/hangfire.md](docs/hangfire.md#running-recurring-job-registrations-in-process).

### Added (AgentSurfaceCliHost)

- The services factory's `AgentSurfaceCliContext` now carries the selected `Operation` and its `Category`, so a host with several service graphs can choose one per operation or category without parsing the arguments again. `OperationCommandLineOptions.OperationSelected` exposes the same hook on the adapter.

### Added (DotNetAgentSurface.Cap)

- `services.ConfigureAgentSurfaceCapApplication(applicationName, defaultGroupName)` makes CAP's default consumer group follow the real application's name instead of the CLI process's entry assembly, so the groups `list-cap-consumers` and `run-cap-consumer` report and use match the real app. See [docs/cap.md](docs/cap.md#matching-the-real-applications-consumer-groups).
- `CapPublisherRuntimeOptions.ProbeAsync` is an optional deeper broker probe that runs after the TCP `ProbeEndpoint`, bounded by `ProbeTimeout`; a failure, hang or exception disables the runtime like an unreachable port. `ProbeTimeout` now bounds the whole probe.
- New optional package `DotNetAgentSurface.Cap.RabbitMq` (`RabbitMQ.Client` 7.2.0 or later) with `UseRabbitMqProbe(Uri | ConnectionFactory)`, an AMQP-level probe (handshake, credentials, virtual host) whose reason names the host but never the user, password or URI. The TCP probe stays the cheap default and `DotNetAgentSurface.Cap` takes no RabbitMQ dependency. Package baseline validation is disabled for the new package until its first preview is published.

### Added (samples)

- `das-samples run-async` is a full-flow sample of `AgentSurfaceCliHost.RunAsync(ctx => catalog, ctx => services)` over one shared lazy app: environment guard, a consumer flag with a credential resolver, `CatalogOnlyCommands`, `ResolveFiltersFromServices` and a SignalR client hub with a URL factory and a typed caller event. It is covered by end-to-end tests that launch the dispatcher. See [samples/README.md](samples/README.md#running-the-run-async-command).

### Changed (samples)

- The seven `net10.0` sample hosts (`Samples.Cli`, `Samples.Mcp`, `Samples.CliAndMcp`, `Samples.Hangfire`, `Samples.Hangfire.Cli`, `Samples.AspNetCore`, `Samples.SignalR`) are now one dispatcher app, `samples/DotNetAgentSurface.Samples` (`das-samples`), with the sub-commands `cli`, `mcp`, `cli-and-mcp`, `hangfire`, `hangfire-cli`, `aspnetcore` and `signalr` ([#142](https://github.com/sommmen/dotnet-agent-surface/issues/142)). No arguments or `--help` lists the commands and exits 0, `<command> --help` prints that command's usage and exits 0, an unknown command or bad option prints usage to stderr and exits 2, and any other failure exits 1. Run `dotnet run --project samples/DotNetAgentSurface.Samples -- <command>`; the web and stdio commands (`mcp`, `cli-and-mcp` without a verb, `aspnetcore`, `signalr`) are long-running, and `--urls <url>` picks the web address. `Samples.LegacyDesktop` stays a separate `net472` project and now follows the same exit-code contract. The checked-in skill snapshots moved to `samples/DotNetAgentSurface.Samples/skills/cli` and `.../skills/hangfire-cli`, and their executable is now `das-samples cli` / `das-samples hangfire-cli`. See [samples/README.md](samples/README.md).

### Added (DotNetAgentSurface.SignalR caller events)

- `SignalRClientMethodOptions.CaptureCallerEvent<T>(name)` keeps only the members of `T` from a caller event, and `CaptureCallerEvent(name, argumentCount, project)` captures it through a projection (redact, reshape, or return `null` to drop the event), so a callback-style hub method can be exposed without leaking the raw arguments. An event that does not fit `T`, or whose projection throws, is not captured and never fails the call.

### Added (AgentSurfaceCliHost adoption)

- `AgentSurfaceCliHost.RunAsync` has an overload that takes `Func<AgentSurfaceCliContext, ...>` catalog and services factories, so an existing application can become an agent CLI without starting it for help, `generate`, `check` or `skill`. New opt-in options: `Credential` (global flag, environment-variable fallback and an optional async `Resolver` that runs only when an operation runs, flowing into `OperationInvocationContext.Credential` and a `CliCredentialAccessor`), `Flags` and `OnFlagsParsed` (consumer flags stripped before parsing and listed in the skill), `ResolveFiltersFromServices`, `Environment` (`AgentSurfaceCliEnvironmentGuard` with `RefusedEnvironments` and an override variable, exit 1 before anything is built), `CatalogOnlyCommands` and `SkillGlobalOptions`. `AgentSurfaceCliHost.IsCatalogOnly(args, extraCommands, globalOptions)` is public. `OperationCommandLineOptions.InvocationContextResolver` lets an adapter host resolve the invocation context only once an operation is about to run. See [docs/cli-usage.md](docs/cli-usage.md#adopting-runasync-without-starting-the-application).
- `AgentSurfaceConfigurationException` (`DotNetAgentSurface.Core`, derives from `ArgumentException`): `AgentSurfaceCliHost` and the command-line adapter report it as a one-line usage error (exit 2), and the default exception mapper marks it a usage failure.

### Added (DotNetAgentSurface.SignalR)

- `AddSignalRClientHub` has an overload that takes `Func<IServiceProvider, Uri>`, validated when the operation runs, and now throws `AgentSurfaceConfigurationException` (still an `ArgumentException`) for a bad hub name, URL, option or an empty hub. `AgentSurfaceCliHost` reports it as a one-line usage error (exit 2) from the catalog factory, so a bad hub URL no longer crashes a CLI, including for `--help`. Connection failures name the category (connection refused, host name could not be resolved, TLS handshake failed, connection timed out) without the URL.

### Added (DotNetAgentSurface.CommandLine build targets)

- New `AgentSurfaceSkillCheckSeverity` MSBuild property (`error` default, or `warning`) for the opt-in `AgentSurfaceSkillCheck` ([#156](https://github.com/sommmen/dotnet-agent-surface/issues/156)). `error` keeps today's behaviour (a stale skill fails the build); `warning` reports it as build warning `DAS003` so `dotnet run -- generate` still works with the check on. Any other value fails the build with error `DAS002`. A failing check under `error` now also prints error `DAS003` naming the escape hatches `-p:AgentSurfaceSkillGenerate=true` and `-p:AgentSurfaceSkillCheck=false`. The exit code of a failing build is unchanged, but the build log gains the `DAS003` error line. See [docs/development/skill-generation.md](docs/development/skill-generation.md#troubleshooting-a-stale-skill-blocks-generate).

### Added (DotNetAgentSurface.Hosting)

- New `AgentSurfaceCliHost.RunAsync(args, catalog, Func<IServiceProvider>, configure)` ([#158](https://github.com/sommmen/dotnet-agent-surface/issues/158)) hosts a catalog as a CLI for an application that owns its composition root. The service factory runs at most once and only when an operation runs, so help, `generate`, `check` and `skill` never build the graph. TOON is the default renderer, results go to standard output and errors to standard error, other `Console.Out` writes during the run go to standard error, `DangerousOperationConfirmationPolicy` is applied, Ctrl+C cancels the operations, and the created provider is disposed unless `DisposeServices` is `false`. The Cli and Hangfire.Cli samples use it, so the Hangfire sample now prints TOON.

### Added (DotNetAgentSurface.SignalR)

- `AddSignalRClientHub` registers opt-in, per-method client-to-server calls on a named hub through a real, host-authenticated `HubConnection` (`Invoke`/`Stream`), with caller-event capture, loopback-only endpoints by default, no redirects, and bounded timeouts, item and event limits. The package now depends on `Microsoft.AspNetCore.SignalR.Client`. The send operations are unchanged. See [features/signalr-vnext.md](features/signalr-vnext.md#client-to-server-hub-calls).

### Added (DotNetAgentSurface.Cap)

- New `DotNetAgentSurface.Cap` package ([#148](https://github.com/sommmen/dotnet-agent-surface/issues/148)) for applications that use [DotNetCore.CAP](https://github.com/dotnetcore/CAP) (`net10.0`, `DotNetCore.CAP` 10.0.0 or later). `AddCapPublishOperation` adds `publish-cap-message` (name, JSON payload, optional headers, callback name and delay; `Confirm` by default). `AddCapConsumerOperations` discovers `[CapSubscribe]` methods and adds one typed `run-cap-consumer-<topic>` operation each, and `AddCapConsumerRunnerOperations` adds `list-cap-consumers` and `run-cap-consumer` for wildcard topics. A consumer runs in-process through CAP's own subscribe invoker, bypassing the broker and storage; callbacks are never published. See [docs/cap.md](docs/cap.md). Package baseline validation is disabled for this package until its first preview is published.

### Breaking changes (CapPublishResult)

- `CapPublishResult` changed from `(Name, MessageId, DelayedUntil)` to `(Name, Topic, MessageId, Status, Error = null, DelayedUntil = null)`, and `publish-cap-message` now fails (exit 1) when the send is not confirmed instead of reporting success for a message that was only stored. **Migration:** construct or deconstruct it with the new positional order (`new CapPublishResult(name, topic, id, CapPublishStatus.Sent)`) or use named properties. Register `services.AddAgentSurfaceCapPublisher()` after `services.AddCap(...)` in a host whose CAP bootstrapper never runs (such as a CLI); otherwise publishing there fails with "stored, not confirmed sent". A host that starts CAP's bootstrapper keeps succeeding, with `Status` `Stored`.

### Added

- `AddAgentSurfaceCapPublisher` (`DotNetAgentSurface.Cap`): a publisher-only CAP runtime for hosts whose CAP bootstrapper never runs. The first publish starts CAP's dispatcher, never the consumers or retry processors. `publish-cap-message` waits up to `CapPublishOperationOptions.SendTimeout` (default 10 s) and reports `Sent`, `Scheduled`, or fails with the first line of the transport error or "stored, not confirmed sent". Every operation that publishes through `ICapPublisher` gets an `events` side effect (`CapPublishEvents`: `Published`, `Failed`, `Pending`). `CapPublisherRuntimeOptions` adds `Enabled`/`DisabledReason` (neither store nor send; report `Skipped`, so no deployed CAP retry processor sends it later), `ProbeEndpoint`/`ProbeTimeout` (an optional TCP probe before the first publish; an unreachable broker disables the runtime with the probe failure as reason) and `FlushTimeout` (default 5 s, bounds the per-operation wait and the flush at host disposal). `ICapPublishOutcomeTracker` exposes the outcomes. See [docs/cap.md](docs/cap.md#publisher-runtime).
- `OperationInvocationResult.SideEffects`: named side-effect reports an `IOperationInvocationFilter` attaches to a successful or failed result. The CLI renders each entry as a root property of its output on stdout (after `--fields`, wrapping a non-object result as `{ result, ... }`; after a blank line for a string result; on stdout next to the stderr error for a failure). The legacy raw-JSON mode (no renderer, no `--output`/`--fields`/`--full`) is unchanged. See [docs/cli-usage.md](docs/cli-usage.md#side-effect-blocks).

### Changed

- `AgentSurfaceApplication` passes the DI-registered `IOperationInvocationFilter` instances to its default `OperationInvoker` (the MCP adapter factory already did), so filters registered with `builder.Services.AddSingleton<IOperationInvocationFilter, ...>()` now also run for CLI invocations.
- `run-cap-consumer` accepts a topic without `CapOptions.TopicNamePrefix`: with prefix `dev`, `orders.created` now runs the same consumer as `dev.orders.created` (the run result reports the prefixed topic). An unknown topic is still a usage error.
- Default list columns in CLI output now rank identifying fields first: exact `id`, `key`, `code`, `name`, `title`, `number`, `status`, `state`, `type`, `email`, then names ending in `Name`/`Number`/`Code`/`Status`/`Title`, then other scalars, then foreign keys (`*Id`) and `*Url`/`*Uri`, taken from the union of the items' properties. A list or wrapped result that lost columns gets a `columns` note (`Showing 4 of 12 columns per item; use --full or --fields to choose.`).
- The CLI's confirmation refusal now names the flags the operation needs: `Pass --confirm.` for a `Confirm` operation, `It is dangerous: pass --confirm --yes.` for a `Dangerous` one, and `--yes is also required: pass --confirm --yes.` after `--confirm` alone. The first sentence is unchanged, and MCP keeps the plain message. `OperationInvocationResult.IsConfirmationRequired` is set when a confirmation-enforcing policy denies.

### Fixed

- The `AgentSurfaceApplication` CLI redirects `Console.Out` to stderr while a command runs, so diagnostics a library writes to the console (such as CAP's RabbitMQ transport printing every connection failure) no longer corrupt the machine-readable result on stdout. MCP stdio mode is unaffected: its transport writes to the raw standard output stream.
- Plain `--fields` no longer fall back to the first empty list when picking the primary list, which left `get country/<guid> --fields id,code` returning the whole `Body` unprojected (an empty `spokenLanguages: []` was "selected"). Only a non-empty list of objects, or an empty list in a list-response shape (a paging sibling such as `totalCount`, or a list named `items`, `data`, `results`, `records`, `value` or `rows`), is the primary list; otherwise plain names select properties of the main object.
- `--fields` with plain names on a single-object result with no list (for example `{ StatusCode, ContentType, Body: { ... } }`) now selects properties of the main object (`Body`, `Json`, `data` or `result`) and keeps the siblings, instead of failing on or ignoring `id`. A name that only matches a root property (`--fields StatusCode`) selects at the root, an unknown name exits 2 listing the main object's fields, and a dotted name such as `Body.id` selects properties of that object.
- The generic HTTP verb commands now enforce the request body of the matched route before sending. A route with a required body (non-nullable `[FromBody]` model or `[Required]`) called without `--body` (or with JSON `null`) exits 2 with ``POST Country requires a request body (CountryMutateModel); pass --body @file.json. See `route post Country`.`` (the hint carries the category when one is set), a route without a body parameter called with `--body` exits 2 with `... does not take a request body; drop --body.`, and an optional body (`EmptyBodyBehavior.Allow`) is sent either way. Nothing is sent in the error cases; the safety gate still runs first. The `--body` help now says it is required when the route takes a body.
- `--help`, skill generation and `OperationTypeNames.Format` no longer overflow the stack on a `Newtonsoft.Json.Linq.JObject` (or any self-referencing sequence/dictionary type) parameter. JSON document types now render as `json` and are never listed as a model; the new public `OperationTypeNames.IsJsonDocumentType(Type)` recognises `JsonElement`, `JsonDocument`, `JsonNode` and its subclasses, and Newtonsoft `JToken` subclasses by name (no Newtonsoft.Json dependency). A JSON document type is a single CLI value, never a repeatable collection, and ASP.NET Core API Explorer records no `SchemaType` for it.
- Input schema generation no longer throws `The depth of the generated JSON schema exceeds the JsonSerializerOptions.MaxDepth setting` for deep request models: it retries with a larger `MaxDepth` and prunes the schema to 8 levels (deeper parts become `{}`), a model that still cannot be described becomes `{}` without losing the operation's other parameters, and a JSON document parameter (`JsonElement`, `JObject`) is described as any JSON value instead of its CLR members. Cyclic models keep their `$ref` cycle. Skill `generate` and the CLI help degrade a single operation or parameter to `json` or an empty object schema instead of failing the whole run.

### Added (repeatable --fields)

- `--fields` can be repeated (`--fields a --fields b`) instead of failing with "Specify --fields at most once.", and accepts space-separated values (`--fields name description` or one `"name description"` token), so an unquoted PowerShell list such as `--fields items.id,items.number` works. After the operation name the flag also consumes following field-name-looking tokens, but only once every positional parameter of the operation is filled; before the operation name or with an unfilled positional the next token is left alone.

### Added (positional CLI parameters)

- `OperationRegistrationOptions.PositionalParameters` (`List<string>`) and `AgentOperationAttribute.PositionalParameters` (`string[]`) name caller-facing parameters the CLI also accepts as ordered bare arguments, so `get order/1` equals `get --path order/1`. `OperationParameterDescriptor.Position` (`int?`) exposes the zero-based position. Only the last positional may be a collection (it takes the remaining tokens); an unknown, ambient or repeated name throws `OperationCatalogException`. A literal `--` ends flag parsing; supplying a parameter both ways or too many positionals exits 2. Help shows `get <path> [--query <string[]>]` and the generated skill references show `` `<path>` / `--path` ``. MCP is unchanged.

### Added (usage errors from operations)

- `OperationUsageException` (derives from `OperationException`) lets an operation report wrong caller input. `OperationInvocationResult.IsUsageError` (and the factory `OperationInvocationResult.UsageFailure(string)`) marks the failure, `DefaultOperationExceptionMapper` keeps the message verbatim, and the CLI exits 2 instead of 1. MCP reports it as any other `OperationException`.

### Added (generic HTTP commands)

- `ApiRouteIndex` (`Create`, `Routes`, `Search`, `Match`, `MatchAnyMethod`, `Suggest`, `Describe`) with the records `ApiRouteInfo`, `ApiRouteMatch`, `ApiRouteParameter` and `ApiRouteDetails` in `DotNetAgentSurface.AspNetCore`. It indexes the API Explorer routes and matches a method and path the way ASP.NET Core routing does (case-insensitive literals, inline constraints, literal-before-parameter precedence), suggests the nearest routes for a miss, and describes a route's parameters, body type and JSON schema.
- `OperationCatalogBuilder.AddApiExplorerHttpCommands(IHost, Action<ApiExplorerHttpCommandOptions>?)` registers generic `get`, `post`, `put`, `patch` and `delete` commands (`<path> [--query k=v]... [--body]`, plus configurable query shortcut flags) and the `routes` and `route` introspection commands. Requests run through the application pipeline with the safety of the verb; a path that matches no route, or a verb the route does not accept, exits 2 with suggestions and sends nothing, and so does a path whose router-selected endpoint is excluded (`Include`, `[AgentSurfaceIgnore]`, `IgnoreApi`) rather than the matched route. See [docs/aspnetcore.md](docs/aspnetcore.md#generic-http-commands).
- `OperationSchemaGenerator.GenerateTypeSchema(Type, string?)` generates a JSON schema for a bare type (for example a request body model) with the same depth, cycle and JSON-DOM safeguards as input schemas; it never throws.
- `ApiRouteDetails.BodyRequired` (`bool` init property, so the record constructor is unchanged) tells whether the route needs a request body; `route <method> <path>` shows it as `BodyRequired`.
- `ApiExplorerHttpCommandOptions.PathExample` (`string`, default `order/{id} (with a concrete id) or /order?itemsPerPage=5`) sets the example in the `--path` help of the verb commands, so it can show a real id shape instead of the misleading `order/123`.
### Added (endpoint opt-out)

- `AgentSurfaceIgnoreAttribute` excludes a controller, action, or minimal API endpoint (`.WithMetadata(new AgentSurfaceIgnoreAttribute())`) from `AddFromApiExplorer`, whatever `Include` returns.

### Added (response headers and binary bodies)

- `--headers` is a new built-in boolean CLI flag (default off). It sets the new `OperationInvocationContext.IncludeResponseHeaders` property, and ASP.NET Core API operations then add a `Headers` object to the result. It is listed in `--help` and in the generated skill's global flags.
- `AspNetCoreEndpointResponse` gains `Headers` (`IReadOnlyDictionary<string, string>`, always populated, case-insensitive, multi-values joined with `, `), `IncludeHeaders`, `BodyFile` and `ContentLength`. The `(StatusCode, ContentType, Body)` constructor is unchanged, and JSON results serialize as before unless `--headers` is passed.
- `AspNetCoreApiExplorerOptions.ArtifactDirectory` (default `%TEMP%/dotnet-agent-surface/artifacts`). A response body that is not text or JSON is no longer decoded as a garbled UTF-8 string: it is written to that directory and the result carries `BodyFile`, `ContentType` and `ContentLength` instead of `Body`.

### Changed (nested output projection)

- `--full` now keeps every column of every list item at every depth, not just untruncated strings. `--fields` addresses nested lists: `items.id,items.name` matches a list by the suffix of its property path (`Body.items`), several lists can be addressed at once, and plain names apply to the primary list (the top-level list, otherwise the shallowest list of objects). Object results without any list select top-level properties. Unknown fields and unknown collection paths still exit 2. Previously an ASP.NET Core result such as `{ StatusCode, Body: { items, totalCount } }` was always trimmed to 4 columns per item with no way to widen it.

### Breaking changes (skill schemas and MCP tool names for same-named operations)

- Skill `generate` and `check` no longer throw `An item with the same key has already been added` when two categories contain an operation with the same name (for example `api country get` and `api order get`). `references/schemas.json` is keyed by the full command path (`api country get`) instead of the bare name, and the unsharded command index and `commands.md` headings show the full command path. **Migration:** regenerate committed skills; consumers of `schemas.json` look schemas up by command path.
- Sharded skills now split schemas like commands: `references/schemas/<category-slug>.json` next to each `references/commands/<category-slug>.md`, which links to it. `references/schemas.json` is only written for unsharded skills and is deleted by `generate` (and reported stale by `check`) once a skill is sharded. **Migration:** regenerate; read schemas from the category file.
- MCP: when an operation name occurs in more than one category, each of those tools is named after its full command path joined with `_` (`api_country_get`), because MCP tool names must be unique. Unambiguous names are unchanged. `McpOperationAdapter.GetToolName(operation)` returns the tool name; `OperationCatalog.GetCommandPath(operation)` returns the command path.

### Added and changed (type names)

- `OperationTypeNames.Format(Type)` and `Format(OperationParameterDescriptor)` render C#-style type names. `OperationParameterDescriptor.SchemaType` is the declared model type behind a JSON-valued input, set through `OperationRegistrationOptions.ParameterSchemaTypes` (parameter name to model type). The input schema of such a parameter is the model's JSON schema.
- ASP.NET Core API Explorer operations fill `SchemaType` for the request body and for complex query inputs, so help shows `--body <json (CountryMutateModel)>` and lists the model's properties, and the skill shows `(json (CountryMutateModel))`.
- Skill command references now print C# type names such as `string`, `int?` and `string[]` instead of `String`, `Nullable`1` and `List`1`. **Migration:** regenerate committed skills. The CLI help word for JSON-valued flags is lowercase `json` instead of `JSON`.
### Added (ASP.NET Core pipeline mode and catalog shaping)

- Inputs that API Explorer reports more than once under the same name (case-insensitive) collapse into one input. A route parameter also bound from the query (`{storeId}` plus a `[FromQuery]` model's `StoreId`) keeps routing and sends its value to the query once. A query key bound by both a model property and a parameter (`CategoryIds` and `Guid[]? categoryIds`) is sent once; its type is the shared type, the array when one type is the array of the other, and JSON otherwise.
- An action that cannot become an operation (more than one body) is skipped instead of failing the whole catalog. `AspNetCoreApiExplorerOptions.OnSkipped` (`Action<ApiDescription, string>`) reports it; by default it is skipped silently.

- `OperationCatalogBuilder.AddFromApiExplorer(IHost app, Action<AspNetCoreApiExplorerOptions>? configure)` registers API Explorer descriptions of a configured, unstarted application. `AspNetCoreInvocationMode.Pipeline` sends each request through the app's full middleware pipeline (built once, lazily, without starting the host). Paths come from the API description, so constrained routes and legacy `UseMvc` controllers work. See [docs/aspnetcore.md](docs/aspnetcore.md#pipeline-mode-and-catalog-shaping).
- `AspNetCoreApiExplorerOptions`: `ConfigureRequest`, `UseEndpointAuthorizationPolicy`, `Include`, `Category`, `Name`, `SafetyLevel` (HTTP-verb default), `FailOnErrorStatus` and `DescribeFailure`. With options, parameters are typed and required from API Explorer, complex query values are sent as one JSON value, and a non-2xx status fails the call.
- `AddAgentSurfaceFromApiExplorer(Action<AspNetCoreApiExplorerOptions>, Action<OperationCatalogBuilder, IServiceProvider>?)`; `RunAgentSurfaceCliAsync` applies the options.
- `AspNetCoreEndpointResponse.Json` and `IsSuccessStatusCode`. JSON bodies serialize as structure.
- Direct mode now sets `HttpContext.User` to the invocation principal and sets the endpoint feature.
- Core: an operation parameter of type `OperationInvocationContext` is injected like `IOperationContext`.

### Breaking changes (ASP.NET Core delegate parameters)

- Generated API Explorer operations have an extra ambient `invocationContext` method parameter. It is hidden from inputs, help and schemas. Code that enumerates `OperationDescriptor.Parameters` sees it as an ambient parameter (`IsAmbient` is `true`), like the cancellation token.

### Fixed (ASP.NET Core pipeline mode and CLI usage errors)

- Pipeline mode owns the request service scope and disposes it (including `IAsyncDisposable` scoped services) after each call, runs `Response.OnStarting` callbacks before the first body write and `Response.OnCompleted` callbacks after the response.
- Route values are put into the request path decoded, as a server does, so values with spaces or non-ASCII characters reach the action unchanged instead of double-encoded. A `/` in a non-catch-all value is sent as `%2F`.
- CLI usage errors no longer echo option values, which can carry secrets: an unknown `--flag=value` reports only `--flag`, and invalid boolean, enum or `--output` values and unexpected positional arguments are reported without the value.

### Fixed (skill line endings)

- Skill `generate` now writes LF line endings on every OS. Before, it used the platform newline, which was CRLF on Windows. Skill `check` now ignores CRLF versus LF, both in the generated files and in the authored-region merge. A skill checked out with `eol=lf` or `core.autocrlf` no longer reports stale, so builds with `AgentSurfaceSkillCheck=true` stop failing.

### Added (hand-written skill guidance and job descriptions)

- A generated `SKILL.md` can now hold hand-written guidance. `generate` keeps the text between `<!-- agent-surface:authored -->` and `<!-- /agent-surface:authored -->` verbatim, and `check` ignores it. It does the same for a frontmatter `description:` line that ends with `# agent-surface:authored`. The first `generate` adds an empty region after the introduction. An unterminated or repeated region makes `generate` exit 1 without writing. See [docs/development/skill-generation.md](docs/development/skill-generation.md#hand-written-content-in-skillmd).
- Every generated `SKILL.md` now contains the empty authored region, so a committed skill is reported stale until you run `generate` once.
- `SkillGeneratorCommand` accepts `skill generate` and `skill check` as well as `generate` and `check`.
- `HangfireWorkflowTestRegistrationOptions.DescriptionFactory` (`Func<Type, string?>`) sets the description of each workflow-test operation. A `null` or blank result keeps the default text. `XmlOperationDocumentationSource.GetSummary(Type)` returns a type's XML `<summary>`, so `options.DescriptionFactory = XmlOperationDocumentationSource.ProbeAppBaseDirectory().GetSummary` uses job class summaries.

### Fixed (options expansion)

- Expanded options types now also expand public writable instance fields. Before, a struct such as `struct Options { public Guid StoreId; }` produced no inputs, and the job ran with `Guid.Empty`.
- A non-nullable value-type member left at its zero value is now optional, unless it is a `Guid` or is marked `required` or `[Required]`. Before, `int Attempt { get; init; }` made `--attempt` required.
- `OperationRegistrationOptions.CanExpand` returns `false` for a type with no constructor parameters, settable properties or writable fields. Expanding such a type explicitly now fails at catalog build with `OperationCatalogException`. Workflow-test registrations fall back to the single JSON options input instead.

### Breaking changes (workflow-test progress)

- `HangfireWorkflowTestResult` gained a positional `Progress` parameter (`IReadOnlyList<HangfireWorkflowProgressEntry>`: `Name`, `Value`, `Updates`) before `Transcript`, so its primary constructor is now `(Job, Status, Elapsed, ArtifactPath, Error, Progress, Transcript)` ([#172](https://github.com/sommmen/dotnet-agent-surface/pull/172)). Code that constructs the record positionally with seven arguments, or deconstructs it positionally, no longer compiles or reads the wrong members; a six-argument constructor without `Progress` is kept, so construction in the previous shape still compiles. TOON and JSON output gain a `Progress` block before `Transcript`; `Progress` is filled only when the host references Hangfire.Console and is an empty list otherwise. **Migration:** use property access (`result.Transcript`, `result.Progress`) or named arguments instead of positional deconstruction or positional construction.
### Breaking changes (workflow-test transcript)

- `HangfireWorkflowTestResult.Transcript` is now `IReadOnlyList<HangfireWorkflowTranscriptEntry>` (`Timestamp`, `Level`, `Category`, `Message`) instead of one string, and it moved to the last constructor parameter: `(Job, Status, Elapsed, ArtifactPath, Error, Transcript)`. TOON output shows the transcript as a table with one row per log entry instead of one string with escaped `\r\n`. With `--output json` it is an array of entry objects instead of a string. **Migration:** read `TranscriptText` for the old single string, and pass the constructor arguments in the new order.

### Added (run every job of your own base types in-process)

- `OperationCatalogBuilder.RegisterDerivedWorkflowTests(Func<IServiceProvider> services, assemblies, baseTypes, configure)` in `DotNetAgentSurface.Hangfire` registers a workflow-test operation for every concrete subclass of the given base types. Open generic definitions such as `typeof(JobBase<>)` are supported, and the job types need no marker attribute or interface. It calls the public `ExecuteAsync(CancellationToken)` or `ExecuteAsync(TOptions, CancellationToken)` and ignores non-public overloads. The service factory runs lazily on the first run, so `--help` and `skill generate` never build the graph. See [docs/hangfire.md](docs/hangfire.md#running-every-job-of-your-own-base-types-in-process).
- Every workflow-test run now resolves the job from its own `AsyncServiceScope` when the provider has an `IServiceScopeFactory`, and disposes it after the run. Scoped dependencies work under `ValidateScopes`.
- `HangfireWorkflowTestRegistrationOptions.ExpandOptions` turns the members of a job's options type into individual inputs (`--store-id`, `--dry-run`) and a flat MCP schema. `HangfireWorkflowTestRegistrationOptions.FailOnUnsuccessful` throws the new `HangfireWorkflowTestFailedException` (an `OperationException`) when a run does not succeed, so the CLI exits 1 and shows the status, error and transcript. Both default to `true` for `RegisterDerivedWorkflowTests` and to `false` elsewhere.
- Core: `OperationRegistrationOptions.ExpandedParameters` expands parameter-object parameters of a delegate registration into one input per constructor parameter and public settable property. `OperationParameterDescriptor.ExpandedFrom` names the originating parameter. A member is required when it is non-nullable and has no default.
- `HangfireWorkflowTestStatus` serializes as its name (`"Succeeded"`), not a number.

### Changed (package dependency floors)

- The published packages now depend on the supported floors instead of the latest releases: `Microsoft.Extensions.*` 10.0.0, `Microsoft.Extensions.AI.Abstractions` 10.0.0 and `Hangfire.Core` 1.8.0. A consumer pinned on an older 10.0.x servicing release with central transitive pinning and `TreatWarningsAsErrors` no longer fails restore with NU1605 or NU1109. Applications still choose newer versions themselves.

### Added (skill generator diagnostics and MSBuild integration, #124, #125)

- `SkillGeneratorCommand` `generate` and `check` now print each `OperationCatalog.DocumentationDiagnostics` entry (an operation with an empty resolved description) to standard error as `warning DAS001: <message>`. Exit codes and standard output are unchanged, and catalogs without diagnostics print nothing extra.
- `DotNetAgentSurface.CommandLine` ships opt-in `buildTransitive` MSBuild targets for executable hosts: `-p:AgentSurfaceSkillCheck=true` runs `check` after build and fails it when the skill reference is stale, and `-p:AgentSurfaceSkillGenerate=true` regenerates it. Off by default; `AgentSurfaceSkillOutputDirectory`, `AgentSurfaceSkillCommandPrefix` and `AgentSurfaceSkillArguments` tune the command.

### Documented (XML documentation requirements, #123)

- README gains a *Descriptions from XML comments* section: the `GenerateDocumentationFile` requirement, `CS1591` guidance, per-host opt-in (`UseXmlDocumentation()`) and the single-file, trimming/AOT and container caveats; `core-catalog.md` and `skill-generation.md` describe the description resolution order.
- The `Samples.Mcp` and `Samples.AspNetCore` hosts now call `UseXmlDocumentation()` so the description-free `TaskTrackerService` operations keep their text; the committed `Samples.Cli` skill snapshot is regenerated (its `schemas.json` was stale) and guarded by a test.

### Added (XML documentation summaries in the satellites, #119, #120, #121)

- **Core seam.** `OperationCatalogBuilder.Add(name, delegate, configure)` and `AddMethod(method, name, configure)` register an operation without an explicit description. It resolves through the builder's documentation source (`UseDocumentation` / `UseXmlDocumentation`): the `<summary>` of `OperationRegistrationOptions.DocumentationMethod` (default: the registered method), then `OperationRegistrationOptions.FallbackDescription`, then an empty description with a `DocumentationDiagnostics` entry (a failure under `RequireDescription`). The overloads that take a description are unchanged and still treat it as explicit text.
- **ASP.NET Core (#119).** `AddFromApiExplorer` uses the `<summary>` of the controller action (`ControllerActionDescriptor.MethodInfo`) or of the Minimal API handler method for the operation description. Lambdas and undocumented handlers keep `Invokes ASP.NET Core {method} /{route}.`.
- **Hangfire (#120).** `RegisterJobs`, `RegisterAllOptionsJobs`, `RegisterAttributeJobs` and `AddHangfireJobTypes` use the `<summary>` of the job's execution method; the job class summary is not consulted. Text assigned through `Enrich` (`Description`) stays explicit and wins. Recurring-job and job-status operations are unchanged, and so are workflow-test operations.
- **MCP-native import (#121).** `AddMcpServerTools` uses the tool method's `<summary>` when it has no `[Description]`, before falling back to the tool `Title` and then the tool name.
- Hosts that do not call `UseDocumentation` / `UseXmlDocumentation` get byte-for-byte unchanged descriptions.

### Fixed (argument routing, dotnet-efcore-mcp#180)

- **Breaking change (behaviour):** with `DefaultSurface = Mcp`, an unknown verb (`verison`) or an unrecognised flag (`--foo`, `-x`) used to start the MCP server. It now prints the usage to stderr and exits 2. Configuration-style arguments (`--Key=Value`, `--Key value`, `/Key=Value`, `Key=Value`) and no arguments still start the server. Migration: a launcher that passes extra non-configuration arguments to the server must stop passing them.
- `--version` / `-v` (alone) is handled for every host: it runs a registered `version` verb, otherwise prints the entry assembly's informational version and exits 0. The root `--help` mentions it.

### Fixed

- The `--fields`/`--full` rejection for text results no longer suggests `--output <toon|json>`, which cannot make field selection apply to text output either.

### Fixed and added (CLI e2e findings from dotnet-efcore-mcp, #106)

- **Output format reaches the host.** `IOperationContext.OutputFormat` (new interface member, recorded in `CompatibilitySuppressions.xml`: only a custom `IOperationContext` implementation must add it, and the library supplies the only implementation hosts receive; `null` without the flag) and `OperationInvocationContext.OutputFormat` carry the CLI's `--output`/`--format` value (`json` or `toon`). `AgentSurfaceApplication.BindOutputFormat(configKey, map)` maps it to a host configuration key before the host is built, via the new `OperationCommandLineAdapter.ReadOutputFormat`. `--fields` / `--full` with an operation that returns a string now exit 2 with `--fields is not supported for this operation's text output` instead of being silently ignored.
- **Required parameters are enforced in the CLI.** A parameter without a default value (`OperationParameterDescriptor.IsRequired`, the same set as the MCP schema's `required` list) must be supplied; otherwise exit 2 with `missing required --name`. Behaviour change: a nullable parameter without a default (`string? name`) was previously passed as `null` and is now required, as it already was over MCP; give it `= null` to keep it optional.
- **Help shows friendly types:** `string`, `integer`, `number`, `boolean`, `string[] (repeatable)`, `object (JSON: prop, ...)` and `Alpha|Beta` for enums instead of CLR names.
- **Unknown operation** exits 2 listing operation names only plus up to three did-you-mean suggestions.
- **`SensitiveKeys`.** `ConfigureSession(o => o.SensitiveKeys.Add("cursorKey"))` makes `cli session show` print `***` for that key.
- **`cli session` and `cli skill` without a subcommand** exit 2 with the usage on stderr.

### Added (CI and release hardening, #89)

- **Lowest-supported-dependency CI job** (`lowest-dependencies` in `ci.yml`). Restoring, building and testing with `-p:UseLowestSupportedDependencies=true` swaps the `PackageVersion` entries in `Directory.Packages.props` for the `Min*Version` floors declared there (ModelContextProtocol 2.3.1, Toon.DotNet 4.1.1, Microsoft.Extensions.* 10.0.0, System.Text.Json 10.0.1). Raise a floor only when the code needs something newer. Run it locally with the same switch.
- **Package validation.** `EnablePackageValidation` is on for every packable project, compared against `PackageValidationBaselineVersion` (the latest nuget.org preview, set in `src/Directory.Build.props`) whenever `dotnet pack` runs; CI packs after testing. Policy: an unintended API break fails the build. An *intentional* `0.x` break is recorded with `dotnet pack -p:ApiCompatGenerateSuppressionFile=true`, which writes a reviewed `CompatibilitySuppressions.xml` next to the project, and is listed under **Breaking changes** here; validation is never disabled. Bump the baseline (and delete the suppressions it made obsolete) after a release that should become the new reference.
- `publish.yml` now runs the tests before packing, so a red build never reaches nuget.org, adds `concurrency` (publishes are serialised, never cancelled) and `timeout-minutes`, and pins `NuGet/login` to the `v1.2.0` commit SHA.

### Fixed (session concurrency, #101)

- `FileAgentSession.Save` no longer loses updates from concurrent CLI processes. It takes a short exclusive lock on `<id>.json.lock`, re-reads the file, applies only the keys the invocation changed and replaces the file atomically. `Set` on the *same* key is still last-writer-wins.
- `IAgentSession.GetOrAdd<T>(key, factory)` and `IAgentSession.Update<T>(key, update)` are new. They are default interface members on `net10.0` (existing implementers keep compiling; the default is a non-atomic get-then-set) and extension methods on `netstandard2.0`. `InMemoryAgentSession` runs them atomically in process; `FileAgentSession` runs them under the cross-process lock against freshly read state and persists immediately (not on `Save`).

### Fixed (global options after built-in subcommands, #102)

- `cli session show|clear` and `cli skill generate|check` now accept global flags (`--session`, `--output`/`--format`, `--fields`, `--full`, `--confirm`, `--yes` and host `AddGlobalOption` flags) after the subcommand as well as before it. `skill` keeps `--output` as its alias of `--out-dir`. Unknown trailing flags still exit 2 with usage text, and `session --help` / `skill --help` list the honoured global flags. New helpers: `OperationCommandLineAdapter.RemoveGlobalFlags` and `RenderGlobalFlagHelp`.

### Added

- `DotNetAgentSurface.Hosting` package with `AgentSurfaceApplication`: one executable and
  one DI composition serving an MCP stdio server and a plain CLI (`<exe> cli <operation>`),
  with host verbs, `AddGlobalOption(name, injectAs, configKey, description)`, an opt-in
  `ICliHostedService` marker, async host disposal, stderr logging and Ctrl+C cancellation.
- `AgentOperationAttribute.Surfaces` / `OperationRegistrationOptions.Surfaces` /
  `OperationDescriptor.Surfaces` (`AgentSurfaces.All|Mcp|Cli`), `OperationCatalog.ForSurface`
  and `McpToolImportOptions.Surfaces`. The CLI adapter and skill generator hide operations
  that are not exposed on the CLI.
- CLI ergonomics: `--name=value`, bare boolean switches, `--no-<name>`, kebab-case parameter
  and operation names, `@file` and `-` values, repeatable array flags, `--format` alias,
  parameter descriptions, defaults, required markers and examples in help.
- `skill generate|check --out-dir`, `SkillGenerationOptions.GlobalOptions` and `CommandPrefix`.
- Session state (#91): `IAgentSession` and `IAgentSessionInitializer` in Core, an in-memory
  `InMemoryAgentSession` for MCP, and a file-backed `FileAgentSession` for the CLI that
  persists across invocations (`--session <id>`, `<APP>_SESSION`, then a hash of the working
  directory), written atomically after a successful run and TTL-pruned.
  `AgentSurfaceApplication.ConfigureSession`, built-in `cli session show|clear`. Never store
  secrets in a session: names and paths only.
- `OperationCommandLineAdapter.FindCommandStart` skips leading global flags, so
  `cli --connection x skill generate` and `cli --connection x --help` work; the adapter now
  maps stdin and renderer exceptions to exit code 1.

### Breaking changes

- **MCP adapter parity (#90).** `AgentOperationAttribute`/`OperationRegistrationOptions` annotation
  hints are now independent and nothing is derived from `SafetyLevel`: `McpOperationAdapter` no
  longer sets `ReadOnlyHint = (SafetyLevel == Safe)` or `DestructiveHint = (SafetyLevel == Dangerous)`;
  an unset hint is not emitted (and `Annotations` is `null` when none is set). Set `ReadOnly`,
  `Destructive`, `Idempotent`, `OpenWorld` and `Title` explicitly where you want them advertised.
- A `string` returned by an operation is now sent to MCP clients verbatim instead of as a quoted
  JSON string, other values use `JsonSerializerDefaults.Web` (camelCase) instead of default
  (PascalCase) options, and `null` yields empty content.
- Exceptions that are not `OperationException`/`McpException`/binding errors no longer expose
  `Exception.Message` to MCP clients: they become `An unexpected error occurred while running
  '<op>'. Correlation id: <id>.` and the exception is logged with that id. The CLI keeps the original
  message. Replace the behaviour with `IOperationExceptionMapper` (`OperationInvokerOptions.ExceptionMapper`).
- Input schemas are generated by `AIJsonUtilities` (as in the SDK): nullable values use
  `"type": ["string","null"]` instead of `"nullable": true`, property names follow the serializer
  options (camelCase by default) instead of the CLR name, and nested objects no longer set
  `additionalProperties: false`. `OperationInvocationContext.RequestId` is always populated by the
  invoker (a generated id when the host supplies none) and the context passed to policies is a copy.
- `Microsoft.Extensions.AI.Abstractions` and `Microsoft.Extensions.Logging.Abstractions` are new
  dependencies of `DotNetAgentSurface.Core`; `System.Text.Json` is 10.0.13.
- The CLI adapter writes `string` results verbatim instead of JSON-quoted, and no longer
  truncates them or applies `--fields` to them; `--output`, `--fields` and `--full` affect
  object results only.
- The CLI parses a value as JSON only for parameters that are not `string`, `char`, `Guid`,
  enum, date or time types; `--name 123` now binds to a `string` parameter as text.
- Multi-line operation errors keep their newlines. Set
  `OperationCommandLineOptions.FlattenOperationErrors` for the old single-line output.
- Adapter flags (`--output`, `--fields`, `--full`, `--confirm`, `--yes`) are only global
  before the operation name or when the operation has no parameter of that name; they are no
  longer stripped from anywhere in the arguments.
- Generated skills show kebab-case flag names (`--context-name`); camelCase still works.
- `SkillGeneratorCommand` accepts `--out-dir` (`--output` still works).
- `OperationCommandLineAdapter.CleanOperationError` behaviour moved behind
  `FlattenOperationErrors`; the adapter constructor gained an optional `options` parameter.
- `AddMcpServerTools` no longer maps the MCP SDK's `McpServerToolAttribute.Destructive`
  (default `true`) to `AgentSafetyLevel.Dangerous`; imported tools are `Safe` and the
  SDK hints are surfaced as MCP annotations (`Title`, `ReadOnlyHint`, `DestructiveHint`,
  `IdempotentHint`, `OpenWorldHint`) instead. Hosts that relied on the old mapping must
  opt in with `options.SafetyMapping = McpToolSafetyMapping.DestructiveIsDangerous`.
  Annotations of imported tools now mirror the SDK attribute values rather than being
  derived from the safety level.
- `OperationInvoker.InvokeAsync` no longer throws `ConfirmationPolicyMissingException`
  or any other pre-invocation exception; it returns a failed `OperationInvocationResult`
  with the actionable message, so the CLI adapter exits with code 1 and the MCP adapter
  returns `IsError = true`. Previously the exception escaped to the host.
- `DotNetAgentSurface.CommandLine` is now a plain library: the stub `Program.cs` host and
  `OutputType=Exe` were removed. Use `samples/DotNetAgentSurface.Samples.Cli` for a
  runnable host.
- `ModelContextProtocol` is now 2.3.1 and `Toon.DotNet` is now 4.1.1; consumers pinning
  older versions must align them.
- `OperationInvoker.InvokeAsync` now fails with a `ConfirmationPolicyMissingException`
  message (as a failed result, see above) when an operation's `SafetyLevel` is `AgentSafetyLevel.Confirm` or
  `AgentSafetyLevel.Dangerous` but no supplied policy implements the new
  `IConfirmationEnforcingPolicy` marker interface (`DangerousOperationConfirmationPolicy`
  is the built-in implementation). Previously, `SafetyLevel` was metadata only:
  an `OperationInvoker` constructed without a confirmation policy would
  silently execute confirm/dangerous operations unconfirmed. Every consumer
  that invokes an operation with `SafetyLevel >= Confirm` must now supply a
  policy implementing `IConfirmationEnforcingPolicy` (for example
  `DangerousOperationConfirmationPolicy`) in `OperationInvoker`'s `policies`.
  See [`docs/development/operation-confirmation.md`](docs/development/operation-confirmation.md#safetylevel-is-metadata-only)
  for details.
- `AddHangfireJobTypes(...)` and `RegisterJobs<TJobBase>`/`RegisterJobs<TJobBase, TOptions>`
  now register operations whose delegate returns the enqueued Hangfire job ID
  (a `string`) instead of discarding it. Invoking these operations through
  `OperationInvoker` now yields the job ID as `OperationInvocationResult.Value`
  instead of `null`. This is a behavioral change for any caller inspecting
  `result.Value` after invoking a job-type or `RegisterJobs<>` operation.

### Added (MCP adapter parity, #90)

- `IMcpServerBuilder.WithOperations(Action<OperationCatalogBuilder>, Action<McpOperationOptions>?)`
  and `WithOperationCatalog(OperationCatalog, ...)` register each operation as an SDK
  `McpServerTool` (`McpOperationTool`) without replacing the list/call handlers, so they compose
  with stdio/custom transports, `WithTools<T>()`, filters, prompts, resources and server
  instructions. Targets resolve from the request's service provider. `McpOperationServer` now
  uses `McpServerOptions.ToolCollection`.
- `IMcpResultRenderer` / `DefaultMcpResultRenderer` (string, `CallToolResult`, `ContentBlock`(s)
  pass-through; Web JSON otherwise; opt-in structured content and output schema).
- Core: `IOperationExceptionMapper`/`DefaultOperationExceptionMapper`, `IOperationInvocationFilter`/
  `OperationInvocationFilter`, `IOperationContext`, `IOperationProgress` (default no-op),
  `OperationInvokerOptions` (filters, mapper, logger, `OperationConfirmationMode.OperationEnforced`,
  target factory), `OperationHints`, `OperationCatalogBuilder.AddMethod`.
- Ambient parameter injection (`McpServer`, `RequestContext<CallToolRequestParams>`,
  `IProgress<ProgressNotificationValue>`, `IServiceProvider`, `ClaimsPrincipal`,
  `IOperationContext`, `IOperationProgress`), excluded from schemas.
- Elicitation-based confirmation (`McpOperationOptions.UseElicitationConfirmation`).
- `McpToolParity.Compare` to diff `tools/list` between the SDK and the adapter, and
  `McpToolImportOptions.ResolveTargetsFromServices`.
- Documented in [`docs/development/mcp-adapter.md`](docs/development/mcp-adapter.md).

### Added

- `McpToolImportOptions` with an `Include` predicate and `SafetyMapping`
  (`McpToolSafetyMapping.None` default | `DestructiveIsDangerous`), used through the new
  `AddMcpServerTools(assembly, targetFactory, configure)` overload.
- `[Description]` on operation parameters is read by the catalog and wins over the XML
  `<param>` text, which remains the fallback. `AddMcpServerTools` benefits automatically.
- Shared adapter contracts in `DotNetAgentSurface.Core`: `AgentSurface` (`Unknown`, `Mcp`,
  `Cli`), the `OperationInvocationContext.Surface` and `RequestId` init properties (set to
  `Mcp`/`Cli` by the adapters), and `OperationException`, whose message is surfaced
  verbatim (including newlines) by both adapters. `OperationInvocationResult.ErrorIsVerbatim`
  marks such failures.
- `publish.yml` now also pushes every `main` build to NuGet.org via trusted publishing.
  One-time setup of the trusted-publishing policy and the `NUGET_USER` secret on nuget.org
  is required before the first push succeeds.

- `AddAgentSurfaceFromApiExplorer` in `DotNetAgentSurface.AspNetCore` now has an
  overload accepting `Action<OperationCatalogBuilder, IServiceProvider>`, so a
  `configure` callback that adds non-HTTP operations (for example a Hangfire
  job registration or a SignalR `AddSignalRSendOperations` call that needs
  `IHubContext<THub>`) can resolve services from the application's DI
  container instead of working around the gap by building the catalog
  outside of `AddAgentSurfaceFromApiExplorer`/`RunAgentSurfaceCliAsync`.
  `RunAgentSurfaceCliAsync` passes `app.Services` to this overload. Purely
  additive: the existing `Action<OperationCatalogBuilder>` overload and every
  caller of it are unaffected.

- Root `OperationCommandLineAdapter` help now explains category drill-down with
  `<category> [<sub-category> ...] --help`, so category-only generated CLIs
  make their positional discovery and invocation model explicit. The CLI
  adapter guide also documents how hosts that opt into the separate
  `SkillGeneratorCommand` surface should advertise `generate` and `check` in
  their own root help.

- `SyntheticPerformContextFactory` and `SyntheticPerformContext` in
  `DotNetAgentSurface.Hangfire`, synthesizing a real (but otherwise
  unconnected) Hangfire `PerformContext` from just `Hangfire.Core`/
  `Hangfire.InMemory` — no running Hangfire server required.
  `RegisterWorkflowTests`/`RegisterAttributeWorkflowTests` now use this
  automatically, so a job base class whose constructor requires a
  `PerformContext`, `IJobCancellationToken`, or `CancellationToken` (a common
  pattern for jobs using Hangfire.Console-style progress logging or job
  metadata) can be registered and run through workflow tests without a
  bespoke `IServiceProvider` from the caller. `SyntheticPerformContextFactory.Create(...)`
  is also public for callers that need a synthetic `PerformContext` outside of
  workflow-test registration. Purely additive: jobs that don't request these
  types are unaffected. See
  [`docs/development/testing-and-open-decisions.md`](docs/development/testing-and-open-decisions.md#workflow-test-construction-of-performcontext-requiring-jobs--resolved).

- `McpOperationServer`'s constructor now accepts an optional
  `serverInstructions` parameter, forwarded to `McpServerOptions.ServerInstructions`
  so consumers can inject custom guidance on how MCP clients should use the
  hosted tools. Purely additive: it defaults to `null`, matching prior
  behavior, for every existing caller. See
  [`docs/development/mcp-adapter.md`](docs/development/mcp-adapter.md#custom-server-instructions).

- `RegisterJobs<TJobBase>`/`RegisterJobs<TJobBase, TOptions>`'s generic
  constraints were relaxed (not tightened) from the concrete
  `HangfireJob`/`HangfireJobWithOptions<TOptions>` base classes to the new
  `IHangfireJob`/`IHangfireJob<TOptions>` interfaces. This is purely additive:
  `HangfireJob`/`HangfireJobWithOptions<TOptions>` now implement the
  interfaces, so every existing greenfield caller keeps compiling unchanged.

- `[HangfireJob]`, `RegisterAttributeJobs(...)`, and
  `RegisterAttributeWorkflowTests(...)` in `DotNetAgentSurface.Hangfire` for
  opt-in, duck-typed discovery of class-based jobs. Existing job hierarchies
  can add the inherited attribute instead of implementing
  `IHangfireJob`/`IHangfireJob<TOptions>`; public conventional
  `Execute`/`ExecuteAsync` methods are selected and ambiguous shapes are
  reported through the existing registration diagnostics. See
  [`docs/development/hangfire-recurring-migration.md`](docs/development/hangfire-recurring-migration.md#choosing-the-right-hangfire-integration).

- `IConfirmationEnforcingPolicy` marker interface in `DotNetAgentSurface.Core`,
  implemented by `DangerousOperationConfirmationPolicy`, identifying a policy
  that enforces `AgentSafetyLevel.Confirm`/`AgentSafetyLevel.Dangerous`
  confirmation. Paired with the new `ConfirmationPolicyMissingException`
  breaking change above.
- `AddHangfireJobStatusOperations(...)` in `DotNetAgentSurface.Hangfire`, adding
  two stable operations: `continue-hangfire-job` (enqueues a follow-up job that
  runs once a given parent job ID reaches a matching state, wrapping Hangfire's
  `AwaitingState`/`ContinueJobWith` behavior) and `get-hangfire-job-status`
  (looks up a background job's current state by ID via `JobStorage`, returning
  `null` for an unknown ID, and an optional dashboard URL when a base URL is
  configured).
- `HangfireJobStatusOperations.ForJob<TJob>()` and
  `ForJob<TJob, TOptions>(TOptions?)` in `DotNetAgentSurface.Hangfire`, building
  the continuation `Job` for `AddHangfireJobStatusOperations` via the same
  "find the public Execute/ExecuteAsync method by convention" discovery
  `RegisterJobs<TJobBase>` uses internally, instead of requiring callers to
  hand-roll `GetMethod(...)` plus a null-coalescing throw at every call site.
  Throws `InvalidOperationException` unconditionally if the job type has no matching method or
  more than one candidate; unlike `RegisterJobs` (which only fails hard under `StrictValidation`),
  `ForJob` has no discovery-report/strict-mode concept and immediately surfaces ambiguity as an error.
- `HangfireJobStatusOperationsOptions.ContinuationOperationName` and
  `StatusOperationName`, letting a consumer register more than one
  continuation target from `AddHangfireJobStatusOperations` in the same
  catalog (for example one per distinct job type) by giving each call's
  `continue-hangfire-job` operation a distinct name. `StatusOperationName` can
  be set to `null` on every call after the first, since a single
  `get-hangfire-job-status` operation already looks up any job ID regardless
  of which call created it. Previously, calling `AddHangfireJobStatusOperations`
  more than once always attempted to register the same two hardcoded operation
  names and threw `OperationCatalogException` from `OperationCatalogBuilder.Build()`.
- `RegisterAllOptionsJobs(...)` in `DotNetAgentSurface.Hangfire`, a one-call,
  assembly-scanning alternative to repeated `RegisterJobs<TJobBase, TOptions>`
  calls. It discovers every concrete job that implements one closed
  `IHangfireJob<TOptions>` interface (including through
  `HangfireJobWithOptions<TOptions>`) and creates the correctly typed options
  input operation for it. A job that implements more than one closed options
  interface is skipped and reported as ambiguous; register those exceptional
  jobs explicitly with `RegisterJobs<TJobBase, TOptions>`.
- `IHangfireJob`/`IHangfireJob<TOptions>` interfaces in
  `DotNetAgentSurface.Hangfire`, so a pre-existing ("brownfield") Hangfire job
  hierarchy — including a CRTP-style base class with constructor parameters
  (for example, one that takes a Hangfire `PerformContext`) — can opt into
  `RegisterJobs<TJobBase>`/`RegisterJobs<TJobBase, TOptions>` discovery without
  rewriting its inheritance chain. See
  [`docs/development/hangfire-recurring-migration.md`](docs/development/hangfire-recurring-migration.md#adopting-a-pre-existing-brownfield-job-hierarchy)
  for a worked example. ([issue #28](https://github.com/sommmen/dotnet-agent-surface/issues/28))
- [`CHANGELOG.md`](CHANGELOG.md) itself, and a PR template checklist item
  reminding contributors to update it for breaking changes.
  ([issue #28](https://github.com/sommmen/dotnet-agent-surface/issues/28))
- `AgentOperationAttribute(string name)` single-argument constructor and
  nullable `Description`, so an operation can be annotated with a name only
  and source its description from XML documentation comments instead of
  duplicating it in the attribute. `Description` was `string`; it is now
  `string?`. Existing two-argument call sites keep compiling and behaving
  identically. Paired with `IOperationDocumentationSource`,
  `XmlOperationDocumentationSource`, `OperationCatalogBuilder.UseDocumentation(...)`/
  `UseXmlDocumentation(...)`, `OperationCatalog.Discover(IOperationDocumentationSource?, ...)`
  overloads, and `OperationCatalog.DocumentationDiagnostics` (surfacing
  operations that still resolved to an empty description). See
  [`docs/development/xml-doc-comments.md`](docs/development/xml-doc-comments.md).

### Changed

- `DotNetAgentSurface.CommandLine`'s TOON output renderer
  (`ToonAgentOutputRenderer`) switched its encoding dependency from
  [Cysharp/ToonEncoder](https://github.com/Cysharp/ToonEncoder) (net10.0-only,
  requiring a hand-rolled `netstandard2.0` fallback writer) to
  [Toon.DotNet](https://github.com/CharlesHunt/ToonDotNet) 1.7.3, which
  supports both `net10.0` and `netstandard2.0` natively. This removed the
  duplicated `netstandard2.0` TOON-writing code path; the `IAgentOutputRenderer`
  boundary and rendered output are unchanged for callers on either target
  framework. `System.Text.Json` is bumped to `10.0.1` for the `netstandard2.0`
  build to match Toon.DotNet's own dependency. See
  [`docs/development/testing-and-open-decisions.md`](docs/development/testing-and-open-decisions.md#toon-and-output-contract--resolved).

- `Hangfire.Core`/`Hangfire.SqlServer` bumped from `1.8.18` to the latest
  stable `1.8.25`, and `Hangfire.InMemory` bumped from `0.9.0` to the latest
  stable `1.0.0`, across `DotNetAgentSurface.Hangfire` and its test/sample
  projects. The `Newtonsoft.Json` 13.0.3 pin remains: `Hangfire.Core` 1.8.25's
  `netstandard2.0` dependency group still selects vulnerable `Newtonsoft.Json`
  11.0.1 transitively. `Hangfire.InMemory` 1.0.0 removed the deprecated
  `DisableJobSerialization` option and changed the default `IdType`; neither is
  referenced by this repository, so no source changes were needed.

### Removed

- `HangfireJobRegistrationOptions.EnrichAsync` — the last remaining
  `[Obsolete]`-marked member in the codebase. It threw at catalog-construction
  time in every version since `0.1.22-preview` (PR #23) and had no remaining
  callers; it has now been deleted outright instead of kept as a permanent
  forwarding shim. Use the synchronous `HangfireJobRegistrationOptions.Enrich`
  callback instead. ([issue #28](https://github.com/sommmen/dotnet-agent-surface/issues/28))

## 0.1.26-preview

PR: [#27](https://github.com/sommmen/dotnet-agent-surface/pull/27) — `test(hangfire): add opt-in SQL Server recurring-operation compatibility coverage`

### Breaking changes

- None. Adds a separate, opt-in `DotNetAgentSurface.Hangfire.SqlServer.Tests.Integration`
  project covering `AddHangfireRecurringOperations(...)` against real
  `Hangfire.SqlServer` storage via Testcontainers; gated behind an environment
  variable and `SkippableFact` so it skips (not fails) offline and in default
  CI runs. No production API changes.

## 0.1.25-preview

PR: [#26](https://github.com/sommmen/dotnet-agent-surface/pull/26) — `feat(trusted-auth): add trusted invocation context authorization`

### Breaking changes

- None for the Hangfire/CLI/MCP catalog surface. ASP.NET Core hosts that rely
  on the host's `IAuthorizationService` for endpoint authorization now have
  authenticated-caller context threaded through core invocation policies;
  anonymous endpoints keep working, but untrusted/missing callers are denied
  by default where authorization was previously not enforced end to end.

## 0.1.24-preview

PR: [#25](https://github.com/sommmen/dotnet-agent-surface/pull/25) — `test(skill-generation): add missing v2 coverage and mark tracking complete`

### Breaking changes

- None. Test-only change adding missing coverage for the v2 `SKILL.md`
  reference generator.

## 0.1.23-preview

PR: [#24](https://github.com/sommmen/dotnet-agent-surface/pull/24) — `docs(hangfire): improve package consumption guidance`

### Breaking changes

- None. Documentation-only: production Hangfire wiring guidance, package
  source mapping, and an explicit compatible `Newtonsoft.Json` 13.0.3
  reference to remediate `Hangfire.Core` 1.8.18's `netstandard2.0`
  transitive advisory (not a suppression).

## 0.1.22-preview

PR: [#23](https://github.com/sommmen/dotnet-agent-surface/pull/23) — `feat(hangfire): add discovery readiness diagnostics`

### Breaking changes

- **`HangfireJobRegistrationOptions.EnrichAsync` marked `[Obsolete]` and made
  to throw at catalog-construction time** if set, instead of being invoked.
  Callers using the removed asynchronous enrichment callback needed to
  migrate to the synchronous `Enrich` callback (added earlier, alongside
  `RegisterJobs`, in PR #18) before upgrading past this version. As of this
  changelog, `EnrichAsync` has been deleted entirely (see "Unreleased"
  above) rather than kept as a permanent throwing shim.

### Added

- Immutable reflection discovery reports (`HangfireJobDiscoveryReport`) for
  registration, skips, warnings, and strict failures; assembly/metadata input
  validation; documented the reflection-registration boundary with trimmed
  and NativeAOT applications.

## 0.1.21-preview

PR: [#21](https://github.com/sommmen/dotnet-agent-surface/pull/21) — `feat(hangfire): document vNext consumer migration`

### Breaking changes

- None new in this PR, but it is the migration guide for the breaking change
  shipped across `0.1.15-preview`–`0.1.17-preview` (below): the eager
  `AddHangfireRecurringJobs(...)` API removal. See
  [`docs/development/hangfire-recurring-migration.md`](docs/development/hangfire-recurring-migration.md).

## 0.1.20-preview

PR: [#19](https://github.com/sommmen/dotnet-agent-surface/pull/19) — `feat(safety): fail closed on Confirm and Dangerous operations (HF-3)`

### Breaking changes

- **Confirm and Dangerous-classified operations now fail closed by default.**
  Invoking a `Confirm`/`Dangerous` operation through the CLI or MCP adapters
  without an explicit confirmation flag (`--confirm` / `--yes`, or the
  equivalent MCP confirmation metadata) now fails the invocation instead of
  executing. Callers that invoke such operations programmatically or from
  automation must pass the confirmation explicitly.

## 0.1.17-preview

PR: [#18](https://github.com/sommmen/dotnet-agent-surface/pull/18) — `feat(hangfire): add class-based job discovery (HF-2)`

### Added

- `HangfireJob`/`HangfireJobWithOptions<TOptions>` base classes and
  `RegisterJobs<TJobBase>`/`RegisterJobs<TJobBase, TOptions>` fluent,
  reflection-based class discovery and registration — the API this
  changelog's "Unreleased" entry above extends with brownfield support.
  `HangfireJobRegistrationOptions.EnrichAsync` was also added here as an
  asynchronous per-type metadata-enrichment hook (later marked `[Obsolete]`
  in PR #23 and removed outright — see "Unreleased" above).

## 0.1.16-preview

PR: [#17](https://github.com/sommmen/dotnet-agent-surface/pull/17) — `fix(hangfire): correct recurring operation defaults`

### Breaking changes

- None. Bugfix follow-up to PR #16: corrected the exception parameter name
  used when `HangfireRecurringOperationsOptions.IsolatedExecutionTimeout` is
  invalid, and fell back to `JobActivator.Current` when no isolated
  `IsolatedJobActivator` is configured (previously `null` was passed through
  unconditionally).

## 0.1.15-preview

PR: [#16](https://github.com/sommmen/dotnet-agent-surface/pull/16) — `feat(hangfire): add stable recurring operations`

### Breaking changes

- **Removed the eager `AddHangfireRecurringJobs(...)` API, `HangfireDiscoveryOptions`,
  and its per-row `Enrich` callback.** There is no compatibility shim — it was
  intentionally not added; the ship has sailed. Replaced by the storage-lazy
  `AddHangfireRecurringOperations(...)` API, which always adds exactly two
  stable operations (`list-recurring-hangfire`, `trigger-recurring-hangfire`)
  instead of one operation per recurring-job row read eagerly from
  `JobStorage` at catalog-construction time. Per-job names, aliases,
  descriptions, and categories have no replacement because recurring jobs are
  now runtime data, not generated operations. See the full migration guide:
  [`docs/development/hangfire-recurring-migration.md`](docs/development/hangfire-recurring-migration.md).

## 0.1.14-preview

PR: [#15](https://github.com/sommmen/dotnet-agent-surface/pull/15) — `Fix NuGet pack failure in AspNetCore package metadata`

This version was originally integrated against [issue #28](https://github.com/sommmen/dotnet-agent-surface/issues/28).

### Breaking changes

- None. Packaging-only fix (added the missing `icon.png`/`README.md` package
  content items to `DotNetAgentSurface.AspNetCore.csproj` so `dotnet pack`
  stopped failing with `NU5046`).

### Earlier history

Versions prior to `0.1.14-preview` (`0.1.1-preview` through `0.1.13-preview`,
PRs [#3](https://github.com/sommmen/dotnet-agent-surface/pull/3)–[#14](https://github.com/sommmen/dotnet-agent-surface/pull/14))
predate this changelog and predate the first Hangfire satellite APIs; see the git history
for their details.


