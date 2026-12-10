# Testing strategy and open design decisions

Cross-surface testing goals and the design questions still open (or already
resolved) for the initial release. See the
[development hub](../../DEVELOPMENT.md) for how this fits with the rest of
the project.

## Testing strategy

Testing should emphasize equivalence across surfaces:

- one catalog operation yields matching MCP, CLI, and reference metadata;
- the same logical input binds to the same invocation arguments;
- defaults, nullability, validation, and errors behave consistently;
- authorization and safety policies execute regardless of adapter;
- generated files are deterministic and snapshot-testable;
- AXI-oriented TOON and explicit JSON output represent equivalent normalized results;
- default projections, truncation notices, empty states, and errors remain compact and actionable;
- MCP stdout contains no logs or incidental text;
- target-framework builds catch accidental use of unavailable APIs.

End-to-end tests should run generated CLI commands and an MCP client against hosts backed by the same sample service. The current suite lives in [`tests/DotNetAgentSurface.Core.Tests.Unit`](../../tests/DotNetAgentSurface.Core.Tests.Unit).

## Open design decisions

The initial prototypes and external research have now resolved the design direction below. Decisions marked **work item** are intentional follow-up tasks before the public API is considered stable.

### Target frameworks and language version — resolved

Target the libraries at `net10.0;netstandard2.0`. The repository's .NET 10 applications get the least-friction experience, while `netstandard2.0` keeps the core usable from older .NET implementations. The `net472` sample validates the downlevel path. Use the latest supported C# compiler (`LangVersion=latest`) during this preview and keep source TFM-uniform where practical; compatibility helpers are preferable to scattered conditional compilation. Do not add more TFMs until a consumer requires them.

### Discovery and registration — resolved

`[AgentOperation]` attributes remain the convention for discoverable public methods, alongside the first-class fluent `OperationCatalogBuilder` for registrations that cannot be expressed naturally with attributes (delegates, aliases, or runtime composition) — consuming both attributed services and explicit registrations, similar in spirit to EF Core's convention-plus-fluent configuration model. Focused diagnostics and registration tests cover the builder as public API.

This escape hatch is exactly what the discovery satellites below build on: Hangfire recurring/class-based/attribute-based jobs, ASP.NET Core endpoints, and native MCP-SDK tools each discover operations at runtime through their own source-specific APIs and register them via `OperationCatalogBuilder.Add(...)` rather than `[AgentOperation]`, without adding new dependencies to `Core`. See [`discovery-satellites.md`](../../features/discovery-satellites.md) for the full viability assessment and design, and the "Discovery satellites" entry below for its remaining backlog.

### Command hierarchy and collisions — resolved

Categories map to deterministic command groups: an operation in category `tasks` is invoked as `tasks <operation>`, with uncategorized operations remaining at the root. Comparisons are normalized case-insensitively, categories and operations are sorted ordinally, and ambiguous effective paths are rejected rather than chosen by reflection order. Discovery emits a diagnostic for duplicate or shadowed metadata; the CLI returns a structured error. The command chain and collision behavior are documented in `README.md`.

### TOON and output contract — resolved

Output is rendered through a small renderer boundary (`IAgentOutputRenderer`), backed by [Toon.DotNet](https://github.com/CharlesHunt/ToonDotNet) 4.1.1 (pinned centrally in `Directory.Packages.props`). Normalized results and schemas are represented internally as JSON-compatible values; TOON is rendered only at the CLI stdout boundary. JSON remains an explicit machine-readable escape hatch (`--output json`), while TOON is the AXI-oriented default. The exact encoder options and newline/escaping contract are pinned and tested so the renderer boundary can absorb a future encoder change without altering operation metadata — as demonstrated by [PR #57](https://github.com/sommmen/dotnet-agent-surface/pull/57), which migrated the encoder from `Cysharp/ToonEncoder` (net10.0-only) to `Toon.DotNet` (net10.0 and netstandard2.0) without changing the boundary itself.

### Projection, truncation, and `--fields` — resolved

Default list/detail projections are compact, include enough identifying state to act, and include total counts for collections where available. Large text is previewed rather than silently omitted, with its total size and a `--full` escape hatch when truncated. Output metadata describes available fields, a configurable default truncation limit (initially 1,000 characters), and `--fields a,b,c` requests additional properties. Unknown fields fail clearly; empty results are explicit; errors use the same structured output contract and exit codes.

### Safety vocabulary and non-interactive confirmation — resolved and documented

`Safe` means no confirmation is normally needed, `Confirm` means the host may require explicit approval, and `Dangerous` means a destructive or high-impact operation that the default policy protects. `DangerousOperationConfirmationPolicy` is the reference policy: it calls an injected confirmation delegate and denies when no approval is available. CLI and MCP hosts must never block waiting for a prompt; non-interactive execution supplies confirmation through host configuration or fails with an actionable denial. This vocabulary describes policy intent, not a security boundary or authorization system; authorization remains a separate policy concern.

### Dependency injection — resolved

Support `Microsoft.Extensions.DependencyInjection` conventions through `IServiceProvider` and constructor injection. Do not introduce a container-specific abstraction or require a particular container package in Core. Consumers may adapt another container to `IServiceProvider`; the invocation pipeline depends only on the BCL interface.

### Schema representation — resolved and documented

The core model represents an operation's inputs as parameter metadata (`OperationParameterDescriptor`), and `OperationSchemaGenerator` projects that metadata into a JSON Schema document. The schema describes an object whose properties are named operation inputs; requiredness comes from optional/default and nullable metadata; DTOs, arrays, enums, and nested records are expanded recursively with cycle protection. The schema is the interchange contract for CLI/MCP inputs, while the descriptor remains the source of truth. Keep schema generation deterministic and do not make JSON Schema nodes part of the invocation model itself.

### Overloads and aliases — resolved

Explicit operation aliases and deterministic overload-collision diagnostics are implemented on the public catalog. Duplicate aliases, case-insensitive collisions, generated help, MCP tool names, and invocation binding are all covered by focused tests.

### Generation model — resolved with future extension

Make the main entry point an explicit generator command that invokes the existing `SkillReferenceGenerator` and supports check or stale detection. Build-time integration is an opt-in MSBuild layer on top of that command, not a replacement for it: the `DotNetAgentSurface.CommandLine` package ships `buildTransitive` targets that run `check` or `generate` after build only when `AgentSurfaceSkillCheck` or `AgentSurfaceSkillGenerate` is set to `true`, so generation is never forced on every build (see [skill generation](skill-generation.md#generator-command-diagnostics-and-msbuild-integration)). `generate` and `check` also report empty-description operations from `OperationCatalog.DocumentationDiagnostics` as warnings on standard error without changing exit codes.

### Packages and namespaces — resolved

Use normal .NET conventions: `DotNetAgentSurface.*` package IDs and namespaces, one package per independently consumable surface (`Core`, `CommandLine`, `Mcp`, and later `Skills` if it becomes a separate runtime/package concern). Keep adapter dependencies isolated and preserve the existing source-linking, XML documentation, and symbol-package metadata.

### Discovery satellites (Hangfire, ASP.NET Core, native MCP tools) — resolved

Assessed as viable in [`discovery-satellites.md`](../../features/discovery-satellites.md); automatic discovery deliberately has no source generator because each source's final composition is only fully known at runtime, not compile time. ASP.NET Core discovery uses `IApiDescriptionGroupCollectionProvider` (`ApiExplorer`) rather than a hand-rolled `EndpointDataSource` walk. All three feed the existing catalog through `OperationCatalogBuilder.Add(...)`; none changes `Core`'s "scan only explicitly annotated methods" philosophy or adds a dependency to `Core`, `CommandLine`, or `Mcp`'s existing outward-facing adapter. Items 19–24 below (including cross-source validation) are all complete; Hangfire discovery has since grown class-based (`RegisterJobs`) and attribute-based (`RegisterAttributeJobs`) variants beyond the original recurring-job satellite.

### Workflow-test construction of `PerformContext`-requiring jobs — resolved

`RegisterWorkflowTests`/`RegisterAttributeWorkflowTests` (`HangfireWorkflowTestCatalogBuilderExtensions`) construct
job instances directly via `ActivatorUtilities.CreateInstance` against the caller-supplied `IServiceProvider` —
there is no enqueue/`JobActivator` round-trip through an actual Hangfire server. Job base classes that only need
DI services and `ILogger<T>`/`ILoggerFactory` always worked with this, but a job base class whose constructor
also requests a Hangfire `PerformContext` (a common pattern for jobs using Hangfire.Console-style progress
logging or job metadata) previously failed, because nothing in that construction path could supply one.

This is resolved by `SyntheticPerformContextFactory`, which builds a real (but otherwise unconnected)
`PerformContext` — backed by a private `Hangfire.InMemory.InMemoryStorage`/`IStorageConnection` and a placeholder
`Job`/`BackgroundJob` pair, mirroring the shape Hangfire's own `InjectContextJobActivator` produces for real
background execution. `WorkflowTestServiceProvider` (the internal `IServiceProvider` used for job construction)
now special-cases `PerformContext`, `IJobCancellationToken`, and `CancellationToken` constructor parameters the
same way it already special-cased `ILoggerFactory`/`ILogger<T>`, mirroring Hangfire's own internal
`CoreBackgroundJobPerformer.Substitutions` map so behavior matches what a job would receive during real
background execution. One synthetic context is created per workflow-test run, tied to that run's own linked
cancellation token (caller cancellation + configured timeout), and disposed when the run completes.

`SyntheticPerformContextFactory.Create(...)` is also public, so code that needs a real `PerformContext` outside
of workflow-test registration (e.g. a bespoke test harness) can call it directly instead of reflecting into
Hangfire's internals by hand. See `samples/DotNetAgentSurface.Samples/Commands/HangfireCliCommand.cs`'s
`ArchiveOldRecordsJob`/`PerformContextWorkflowJob` for a worked example, and `IHangfireJob`'s XML docs for the
distinction between the enqueue path (real `JobActivator`, no synthesis needed) and the workflow-test path
(direct construction, synthesis required).

### Explicit-metadata registration and source generation — work item

Add an additive Core registration API that accepts explicit operation and parameter descriptors with a generic asynchronous handler, while retaining the current delegate-based `OperationCatalogBuilder.Add(...)` overloads. This must decouple operation schema from `Delegate.Method.GetParameters()` so dynamic discovery sources can supply their already-known metadata directly. The ASP.NET Core satellite can then replace its `System.Reflection.Emit` wrapper generation with an explicit descriptor and a generic endpoint-invocation handler. Validate invoker binding and generated CLI, MCP, and skill schemas against the descriptor metadata; preserve delegate-registration behavior; and cover the new API with focused Core and ASP.NET Core tests. This also improves trimming and Native AOT compatibility and provides a reusable foundation for other dynamic sources such as Hangfire, plug-ins, OpenAPI imports, or database-defined commands.

Explore an optional source-generation path for statically known, explicitly annotated, or explicitly registered operation sets. It could generate descriptors and invocation wrappers at build time for hosts that prefer no runtime dynamic assembly generation and need stronger trimming or Native AOT support. It is complementary to—not a replacement for—the runtime ApiExplorer, Hangfire, and MCP discovery paths above: route conventions, plug-ins, and endpoint mappings can make those sets unknowable until the host is composed. Any generator must remain opt-in, preserve the existing runtime-discovery APIs, and demonstrate equivalent catalog validation and CLI, MCP, and skill projections.

Documentation text is part of this work item rather than a separate generator. The evaluation in [source-generated documentation source evaluation](xml-doc-source-generator-evaluation.md) (issue #122) concludes: a standalone source-generated `IOperationDocumentationSource` is **no-go for now** because descriptions are not what blocks trimming or Native AOT (discovery and invocation are reflection-based and Core has no trim annotations), and **go later** as an extra output of the descriptor/invoker generator above, keyed by documentation comment ID and registered ahead of `XmlOperationDocumentationSource` through `CompositeOperationDocumentationSource`. Prerequisites: align `DocumentationCommentId.Get` with the compiler for constructed generic types, mark Core trim/AOT-analyzable, and extract the shared text normalizer. Estimated at 8 to 12 person-days once those are in place.

### Planned work items

1. **Completed.** Fluent/delegate registration alongside attributes — see "Discovery and registration" above.
2. **Completed.** Category-based command routing, deterministic collision diagnostics, and README command-chain documentation — see "Command hierarchy and collisions" above.
3. **Completed.** Renderer abstraction and Toon.DotNet-backed TOON output with explicit JSON mode — see "TOON and output contract" above; [PR #57](https://github.com/sommmen/dotnet-agent-surface/pull/57) migrated the encoder from `Cysharp/ToonEncoder` to `Toon.DotNet`.
4. **Completed.** AXI-oriented projections, configurable truncation, `--fields`, `--full`, total counts, and structured empty/error output — see "Projection, truncation, and `--fields`" above.
5. **Completed.** Overload and alias support with deterministic naming rules — see "Overloads and aliases" above.
6. **Completed.** Explicit generator CLI command, plus opt-in `buildTransitive` MSBuild targets (`AgentSurfaceSkillCheck`/`AgentSurfaceSkillGenerate`, off by default) and documentation-diagnostic warnings from `generate`/`check` — see "Generation model" above.
7. **In progress (Phase 1 and selected Phase 2 complete).** Source operation and parameter descriptions from C# XML documentation comments so annotations stop duplicating text the code already carries — see [XML documentation comments as operation metadata](xml-doc-comments.md) and the open GitHub issues for the remaining Phase 3 backlog (ASP.NET Core/Hangfire class-job XML integration, native MCP XML fallback, and optional source-generated documentation source).

### AXI best-effort compliance — resolved

The CLI surface follows [AXI](https://github.com/kunchenguid/axi/blob/main/.agents/skills/axi/SKILL.md) conventions as a best-effort target. AXI defines ergonomic standards for agent-facing CLIs. The library itself is framework-agnostic; AXI compliance lives in the CLI adapter layer (`DotNetAgentSurface.CommandLine`). Items 7–13 below, capturing the AXI gaps identified during design, are all complete (58 Core and 7 command-line tests passed):

7. **Completed.** AXI exit codes: `0` for success (including idempotent no-ops), `1` for errors, `2` for usage errors. Structured errors go to stdout with actionable suggestions; dependency internals are not leaked.
8. **Completed.** AXI `--help` on every subcommand and per-subcommand flag validation. Unknown flags are rejected with the command's valid flag list inlined in the error message.
9. **Completed.** The no-argument route is content-first: it shows the most relevant live operation output rather than a full usage manual, identifies the executable and its purpose, and includes only a few contextual next-step commands when useful.
10. **Completed.** A lightweight version fast path: `-v`, `-V`, and `--version` print only the version and exit `0` without constructing the catalog, service provider, or command graph.
11. **Completed.** Idempotent operation semantics: applying an already-applied state succeeds with exit code `0` and a brief acknowledgement rather than failing. Adapter/operation metadata is exposed so hosts can opt into this behavior without guessing from result text.
12. **Completed.** No interactive prompts exist in the CLI surface. Every operation is completable with flags alone; missing required values fail immediately with a clear error.
13. **Completed.** stderr is reserved for debug/progress logging only; log messages are never mixed into stdout. Optional session-hook and generated agent-skill integration remain deliberately out of scope here because they require explicit host/user installation intent.

### Packaging and publishing readiness — resolved

The library is published to NuGet-compatible feeds while the public API is still pre-1.0. The repository's `/dotnet-packable` skill conventions were applied and the packability gate has since been removed:

14. **Completed** — added `Nerdbank.GitVersioning` for automated git-height-based semantic versioning. A root [`version.json`](../../version.json) drives the version (public release ref `main`); `Directory.Build.props` no longer sets a manual `<Version>` property.
15. **Completed** — added `DotNet.ReproducibleBuilds` for deterministic builds, SourceLink integration, and normalized source paths, with `ContinuousIntegrationBuild` enabled for GitHub Actions.
16. **Completed** — the repository-level `README.md` and package icon are packed at the NuGet package root; package metadata, XML documentation, `.nupkg`, and `.snupkg` contents are verified as part of `dotnet pack`.
17. **Completed** — the `IsPackable=false` preview gate no longer exists in `src/`; every library under `src/` (`Core`, `CommandLine`, `Mcp`, `Hangfire`, `AspNetCore`) is packable by default. Samples and tests remain `IsPackable=false` (they are not meant to be published).
18. **Completed** — [`.github/workflows/publish.yml`](../../.github/workflows/publish.yml) checks out with `fetch-depth: 0`, restores/builds/tests before packing, and publishes to GitHub Packages and NuGet.org (trusted publishing) on every push to `main` (plus NuGet.org for stable releases or an explicit `publish_nuget` manual run), using `--skip-duplicate` for repeatable publishing. Packages have been published and consumed by at least one external project (`DotNetAgentSurface 0.1.14-preview`). See the root [prerelease packages guide](../prerelease-packages.md) for the GitHub Packages consumption steps and [local package guide](../local-packages.md) for a credential-free local `dotnet pack`-based workflow.

Discovery satellites (see [`discovery-satellites.md`](../../features/discovery-satellites.md)):

19. **Completed** — added `IsIdempotent` registration support and retained bound delegate targets for closure and instance-delegate discovery contracts (`e66520f`).
20. **Completed** — added native MCP-SDK tool ingestion through `AddMcpServerTools(...)` (`0d7a834`). It maps name, `DescriptionAttribute`/title, idempotency, and destructive safety. `ReadOnly` and `OutputSchemaType` have no `OperationDescriptor` equivalent and remain MCP-projection concerns. Tests cover catalog, CLI, MCP, invocation, and skill output.
21. **Completed** — added the `DotNetAgentSurface.Hangfire` satellite and `AddHangfireRecurringJobs(...)` (`8f05d49`). It discovers recurring jobs from Hangfire storage, triggers through the supplied manager, defaults to confirmation, and supports optional metadata enrichment with `Hangfire.InMemory` coverage.
22. **Completed** — added the `DotNetAgentSurface.AspNetCore` ApiExplorer satellite (`be7a47a`). It discovers MVC and Minimal API endpoints, invokes anonymous route delegates in-process, and catalogs protected endpoints with their authorization metadata.
23. **Completed — authorization caller context.** Core now carries a trusted host-supplied `OperationInvocationContext` (resolved `ClaimsPrincipal` plus optional credential), and CLI/MCP forward it without accepting operation JSON as identity input. `AspNetCoreEndpointAuthorizationPolicy` combines endpoint `IAuthorizeData` through the host's real authorization services, honors `IAllowAnonymous`, and fails closed without an authenticated principal. Focused tests cover protected, anonymous, and allowed endpoint execution.
24. **Completed — cross-source validation.** Focused Core/MCP (8), ASP.NET Core (2), and Hangfire (3) test suites pass, confirming each source populates the shared catalog and its relevant projections. `DotNetAgentSurface.Samples.Hangfire` was added and manually validated end to end: it discovers two recurring jobs through `AddHangfireRecurringJobs`, demonstrates per-job metadata enrichment, and confirms invocation only enqueues the job (verified via `IMonitoringApi`) without starting a `BackgroundJobServer`. `DotNetAgentSurface.Samples.AspNetCore` was extended with `AddFromApiExplorer`, combining its attribute-discovered `TaskTrackerService` operations with two new Minimal API routes (`/demo/ping` anonymous, `/demo/secret` protected); manual validation confirmed `aspnet_get_demo_ping` executes successfully and `aspnet_get_demo_secret` is cataloged but its invocation is denied (HTTP 400) because Core does not yet forward a trusted caller context — this is the expected deny-by-default behavior from work item 23, not a gap in this item. Both samples are documented in `samples/README.md`.
25. **Completed — Hangfire vNext HF-1.** Superseded the eager `AddHangfireRecurringJobs(...)` catalog with `AddHangfireRecurringOperations(storage, jobManager, ...)`, which adds the stable `list-recurring-hangfire` and `trigger-recurring-hangfire` operations without querying storage at catalog-construction time. Invocation uses the current recurring-job storage state; list output is deterministically ordered and trigger rejects unknown job ids before touching Hangfire. The stable `TriggerRecurringHangfireResult` acknowledgement contains `JobId`, `Status`, `EnqueueId`, and `TriggeredAt`: configured-storage mode returns `enqueued`/`rejected` and deliberately only acknowledges enqueueing, while explicit isolated in-memory execution returns `succeeded` only after the job completes. Isolated execution is cancellation/timeout bounded and uses an empty global filter provider so default Hangfire automatic retries cannot delay an observable failure. Eleven focused `Hangfire.InMemory` tests cover the runtime contract, and `DotNetAgentSurface.Samples.Hangfire`/`samples/README.md` demonstrate configured-storage enqueueing, rejection, and isolated execution. Deferred vNext milestones: HF-2 class discovery/options binding, HF-3 fail-closed safety enforcement, HF-4 migration/source generation/diagnostics, and HF-5 broader docs/sample polish. Legacy non-`V2` managers still cannot report a stale job that disappears between lookup and `Trigger(...)`, because the legacy method has no return value.
26. **Completed — Hangfire vNext HF-2.** Added `RegisterJobs<TJobBase>(this OperationCatalogBuilder, ...)` and `RegisterJobs<TJobBase, TOptions>(this OperationCatalogBuilder, ...)` in `HangfireJobRegistrationCatalogBuilderExtensions`, reflection-only class discovery at catalog-construction time that never resolves or constructs a job instance; each discovered type gets a deferred enqueue delegate that only submits the job through `IBackgroundJobClient` (never Hangfire storage) when the resulting operation is later invoked. Discovery finds every concrete, non-abstract, non-open-generic class assignable to `TJobBase` exactly once, including inherited and closed-generic types; the execution method is selected from `HangfireJob`/`HangfireJobWithOptions<TOptions>`'s conventional shapes or a caller-supplied `MethodSelector`. Options-based jobs bind JSON input to `TOptions` before enqueueing; malformed input fails the operation (`Succeeded == false`) without enqueueing. Naming/base-type/method-selection collisions and invalid `MethodSelector` results raise `HangfireJobRegistrationDiagnostic`s — permissive by default (skip and continue), or `OperationCatalogException` when `StrictValidation = true`. `Enrich` reuses existing metadata conventions and never downgrades an operation's dangerous/safety classification. Issue #28 later relaxed the `TJobBase` constraint from the concrete `HangfireJob`/`HangfireJobWithOptions<TOptions>` base classes to the new `IHangfireJob`/`IHangfireJob<TOptions>` interfaces (which those base classes now implement) so pre-existing/brownfield job hierarchies — including CRTP-style base classes with constructor parameters — can adopt discovery-based registration without rewriting their inheritance chain; the previously-`[Obsolete]` `EnrichAsync` callback was removed outright rather than kept as a startup-time throw (see `CHANGELOG.md`). 21 focused tests cover discovery, exclusion, ambiguity (both diagnostics modes), options binding (success and failure), inherited/closed-generic discovery, custom method selection, and deterministic ordering. `DotNetAgentSurface.Samples.Hangfire` and `samples/README.md` demonstrate both APIs end to end alongside the existing predicate-based `AddHangfireJobTypes` satellite. Deferred: HF-3 fail-closed Confirm/Dangerous enforcement, HF-4 migration/source-generation/diagnostics, and HF-5 broader docs/sample polish. Not yet exercised: real DI-container/`BackgroundJobServer` activation (tests use a recording `IBackgroundJobClient` fake plus a minimal service-provider stub, consistent with HF-1's `Hangfire.InMemory`-only scope); a future milestone could add an end-to-end integration test that resolves and runs a discovered job through a real `BackgroundJobServer`. The plan's note that this discovery shape should "later be usable by a source generator" is unaddressed by this slice (tracked under HF-4).
27. **Completed — Hangfire workflow testing harness.** Added `HangfireWorkflowTestCatalogBuilderExtensions.RegisterWorkflowTests<TJobBase>(...)` / `RegisterWorkflowTests<TJobBase, TOptions>(...)` so an agent-facing CLI can invoke a discovered job directly — resolving it from DI when registered, or activating it via `ActivatorUtilities` (including `ILogger<T>` constructor parameters, which required constructing `Microsoft.Extensions.Logging.Logger<T>` directly rather than through `ILoggerFactory.CreateLogger(string)` because the latter's `Logger` type fails `ActivatorUtilities`' assignability check against an `ILogger<T>` parameter) — without starting a `BackgroundJobServer` or requiring Hangfire storage. Execution captures the job's full `ILogger` transcript in memory and returns a serializable `HangfireWorkflowTestResult` (success/failure, transcript lines, elapsed time, exception detail); a caller-supplied timeout is enforced with a linked `CancellationToken`, but cancellation is **cooperative only** — a job that ignores its token can still run past the requested timeout. `HangfireWorkflowTestRegistrationOptions` optionally writes the transcript to a file under an `ArtifactDirectory` so long transcripts can be retrieved as an artifact instead of solely through stdout. 10 new focused tests cover DI-resolved and activator-constructed jobs, options binding, timeout/cancellation reporting, transcript capture, and artifact file output; the full `DotNetAgentSurface.Hangfire` test suite (59 tests) passes with no regressions. Deferred: MCP's `2025-06-18`/draft spec has a notion of long-running/asynchronous tool calls, but it is unclear whether the `ModelContextProtocol` C# SDK currently supports that shape end-to-end — wiring this harness into the MCP adapter (versus the CLI, where a process simply runs to completion or times out) is out of scope here and tracked as a future work item below.
28. Evaluate exposing the Hangfire workflow testing harness through the MCP adapter once the `ModelContextProtocol` C# SDK's support for long-running/asynchronous tool invocations (as described by the MCP spec) is confirmed to be usable; until then, agents can only reach the harness through the CLI, where a synchronous process run with an enforced timeout is an acceptable substitute for a long-running-work protocol feature.
29. **Completed — Hangfire attribute-based (duck-typed) discovery ([PR #56](https://github.com/sommmen/dotnet-agent-surface/pull/56)).** Added `[HangfireJob]`, `RegisterAttributeJobs(...)`, and `RegisterAttributeWorkflowTests(...)` in `DotNetAgentSurface.Hangfire`, an inherited-attribute counterpart to `RegisterJobs`/`RegisterAllOptionsJobs` for job hierarchies that already implement their own, unrelated marker interface: annotating the type (or a shared base class) opts it into the same conventional `Execute`/`ExecuteAsync` shape matching and `HangfireJobDiscoveryDisposition` diagnostics without requiring `IHangfireJob`/`IHangfireJob<TOptions>` or changing the type's interface list. Documented in `README.md`, `CHANGELOG.md`, and [`hangfire-recurring-migration.md`](hangfire-recurring-migration.md#attribute-based-duck-typed-discovery).

## Definition of an initial usable release

The first usable release should let a consumer annotate a simple service method, build a validated catalog, expose it through both an MCP stdio host and a CLI, and generate a complete skill directory. A test must demonstrate that all outputs originate from the same descriptor and invoke the same service through the same policy pipeline.
