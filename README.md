# .NET Agent Surface

.NET Agent Surface is a small library and framework for exposing an application's existing capabilities to people and AI agents through three synchronized surfaces:

- an [MCP](https://modelcontextprotocol.io/) server;
- a command-line interface;
- generated agent skill documentation.

Implement an operation once, annotate it explicitly, and generate every surface from the same catalog.

> This project is a preview: the public API described here is implemented and tested, but still pre-1.0 and may change between preview releases. See [Status](#status) below.

## Motivation

Applications often implement MCP tools, CLI commands, and agent instructions independently. That duplicates metadata, invocation logic, validation, security policy, examples, and documentation—and allows those surfaces to drift apart.

.NET Agent Surface will use one `OperationCatalog` as their source of truth:

```text
Existing application services
          |
 [AgentOperation] methods
          |
     OperationCatalog
      /      |       \
    MCP     CLI    SKILL.md
```

The catalog will discover only explicitly annotated operations and describe their:

- stable name and human-readable description;
- invocation target (`MethodInfo` or delegate);
- parameters, required values, and defaults;
- input JSON Schema and return type;
- category and safety level;
- examples and documentation.

Adapters will use that metadata to expose equivalent behavior over MCP and the CLI and to render deterministic skill files. The generated CLI will also target the [Agent eXperience Interface (AXI)](https://github.com/kunchenguid/axi/blob/main/.agents/skills/axi/SKILL.md) conventions so agents can discover and consume operations with fewer calls and fewer tokens.

## ASP.NET Core API Explorer

Register the ASP.NET Core satellite after `AddEndpointsApiExplorer()` and map every route before resolving the catalog. The registration is lazy, so this is naturally true for routes mapped before `app.RunAgentSurfaceCliAsync` or a request that injects `OperationCatalog`.

```csharp
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddAgentSurfaceFromApiExplorer(catalog =>
    catalog.AddFromType<CustomerOperations>());

var app = builder.Build();
app.MapControllers();
app.MapGet("/health", () => Results.Ok());

return await app.RunAgentSurfaceCliAsync(args);
```

`AddAgentSurfaceFromApiExplorer` registers both `OperationCatalog` and `OperationInvoker`. API Explorer operations expose body, route, and query parameters, then invoke the mapped endpoint in-process; no Kestrel listener is started by `RunAgentSurfaceCliAsync`. API Explorer publishes Minimal API descriptions during host startup, so the runner also discovers otherwise-undescribed **parameterless** Minimal API routes from the mapped route data. Parameterized Minimal API operations require API Explorer descriptions and therefore are not available until ASP.NET Core has populated them. Hosts can check `AgentSurfaceCliInvocation.IsInProgress` from the current asynchronous flow while a CLI command is being dispatched; use a separate early host-construction signal for decisions made before the runner starts.

If an operation added through `configure` needs a service resolved from the application's `IServiceProvider` — for example an `IHubContext<THub>` for a `AddSignalRSendOperations` registration or a scoped service — use the overload that also passes the provider:

```csharp
builder.Services.AddAgentSurfaceFromApiExplorer((catalog, services) =>
{
    catalog.AddFromType<CustomerOperations>();
    catalog.AddSignalRSendOperations<ChatHub>(services.GetRequiredService<IHubContext<ChatHub>>());
});
```

The provider passed to `configure` is the application's root `IServiceProvider` (`RunAgentSurfaceCliAsync` passes `app.Services`); resolve scoped services through `services.CreateScope()` rather than resolving them directly from the root provider.

## Proposed usage

```csharp
public class CustomerOperations
{
    private readonly ICustomerService customerService;

    public CustomerOperations(ICustomerService customerService)
    {
        this.customerService = customerService;
    }

    [AgentOperation(
        "find-customer",
        "Find a customer by email address",
        Category = "customers")]
    public Customer FindCustomer(string email)
    {
        return customerService.FindByEmail(email);
    }
}
```

The same operation could then be available as:

```text
myapp-cli customers find-customer --email customer@example.com
```

The category is the command group and the operation name is the leaf command. Nested categories extend the chain from left to right (for example, `projects archived list`), while an operation without a category stays at the root (`myapp-cli find-customer ...`). Category and operation lookup is case-insensitive, but help output is sorted using ordinal rules so the result is deterministic. Two operations that normalize to the same full command path are rejected during catalog construction; the CLI reports the collision as a structured error rather than selecting one based on discovery order.

One executable can serve both surfaces. `DotNetAgentSurface.Hosting` provides
`AgentSurfaceApplication`: `myserver` runs the MCP stdio server and `myserver cli <operation> ...` runs the
CLI over the same `Microsoft.Extensions.Hosting` composition. See
[docs/development/cli-adapter.md](docs/development/cli-adapter.md#dual-surface-hosting) and
`samples/DotNetAgentSurface.Samples.CliAndMcp`. A `string` result is printed verbatim; flags accept
`--name=value`, bare booleans, `--no-name`, kebab-case names, `@file` and `-` (stdin) values.

CLI operation output defaults to token-efficient TOON. Use `--output json` for compact JSON (or `--output toon` explicitly). For object lists, `--fields name,id` selects output fields; `--full` disables the default truncation of long string values. `--fields` and `--full` apply to object results only; with an operation that returns a string they exit 2 instead of being ignored. The requested format is available to operations as `IOperationContext.OutputFormat`, and `AgentSurfaceApplication.BindOutputFormat(configKey)` maps it to a host configuration key so string-returning hosts can render JSON. Missing required parameters exit 2 (`missing required --name`), and `ConfigureSession(o => o.SensitiveKeys.Add("key"))` masks a session value in `cli session show`.

It is also exposed as an MCP tool named `find-customer` and an entry in generated skill documentation. The category-chain behavior is the current routing decision; the fluent registration, diagnostics, projection, and output-rendering work needed to complete it are tracked in [docs/development/testing-and-open-decisions.md](docs/development/testing-and-open-decisions.md#planned-work-items).

## Descriptions from XML comments

An operation does not have to repeat its description in the attribute. Name-only `[AgentOperation("find-customer")]` takes its description from the method's `<summary>` and its parameter descriptions from `<param>` (a `[Description]` attribute on a parameter wins over `<param>`; `OperationDocumentationOptions.IncludeRemarks` appends `<remarks>` to the description); text written explicitly (`[AgentOperation("name", "description")]`, or the description passed to `Add(...)`) always wins, and a host that never opts in produces byte-for-byte the same output as before. Resolution order: explicit text, then `<summary>`, then the text synthesized by a satellite, then empty with a diagnostic in `OperationCatalog.DocumentationDiagnostics`.

```csharp
public class CustomerOperations
{
    /// <summary>Find a customer by email address.</summary>
    /// <param name="email">The customer's email address.</param>
    [AgentOperation("find-customer", Category = "customers")]
    public Customer FindCustomer(string email) => customerService.FindByEmail(email);
}

var catalog = new OperationCatalogBuilder()
    .UseXmlDocumentation()                  // or OperationCatalog.Discover(XmlOperationDocumentationSource.ProbeAppBaseDirectory(), typeof(CustomerOperations))
    .AddFromType<CustomerOperations>()
    .Build();
```

Consumer requirements:

- The project that declares the operations must emit its documentation file. `DotNetAgentSurface.*` packages and the samples already do; your own assemblies need:

  ```xml
  <PropertyGroup>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <!-- Optional: doc comments are opt-in per member; silence "missing XML comment" (CS1591). -->
    <NoWarn>$(NoWarn);CS1591</NoWarn>
  </PropertyGroup>
  ```

  Without `GenerateDocumentationFile` no `<AssemblyName>.xml` exists and descriptions silently stay empty. Once the file is enabled, every undocumented public member raises `CS1591`, which becomes an error under `TreatWarningsAsErrors`; suppress it as shown or document those members.
- `UseXmlDocumentation()` probes `AppContext.BaseDirectory` for `<AssemblyName>.xml` next to each declaring assembly. `ProjectReference` and `PackageReference` consumers receive the file beside the DLL by default.
- Opt in per host: calling `Discover(...)` or `AddFromType(...)` without a documentation source ignores `<summary>`. Use `OperationDocumentationOptions.RequireDescription` to fail catalog construction when an operation still has no description.

Deployment caveats:

- **Single-file publish** does not embed the `.xml`; it stays a loose file beside the executable unless you configure `IncludeAllContentForSelfExtract` or copy it explicitly.
- **Trimming and Native AOT** do not delete the file, but a trimmed app may not keep the reflection metadata needed to resolve each method, so descriptions can be missing. Generate the skill snapshot at build time (`generate`/`check`) and ship that instead of relying on runtime lookup.
- **Containers** that copy only the published DLLs must also copy the `.xml` files.
- A missing or unreadable `.xml` is never an error: the host falls back to explicit descriptions only.

## Planned outputs

A consuming application should be able to produce separate host processes and generated documentation from one shared automation assembly:

```text
MyApp.Automation.dll       Shared catalog and invocation logic
MyApp.McpServer.exe        MCP stdio server
myapp-cli.exe              Human and agent CLI
skills/
  customer-management/
    SKILL.md
    references/
      commands.md
      schemas.json
```

Keeping the MCP server outside a WinForms or WPF process prevents protocol traffic from being mixed with GUI output. A Windows service can either host the shared services directly or expose them to separate hosts through named pipes or HTTP.

To keep the committed skill directory current, a host that references `DotNetAgentSurface.CommandLine` can opt in to an after-build check with `-p:AgentSurfaceSkillCheck=true` (or regeneration with `-p:AgentSurfaceSkillGenerate=true`); nothing runs by default. See [skill generation](docs/development/skill-generation.md#generator-command-diagnostics-and-msbuild-integration).

## Compatibility and dependencies

`Core`, `CommandLine`, and `Mcp` multi-target `net10.0;netstandard2.0`, which covers .NET Framework 4.6.1+ (the `samples/DotNetAgentSurface.Samples.LegacyDesktop` sample validates the downlevel path against a real `net472` host). Building blocks:

- [MCP C# SDK](https://www.nuget.org/packages/ModelContextProtocol/) for MCP hosting and tool adaptation;
- [System.CommandLine](https://www.nuget.org/packages/System.CommandLine) for generated CLI commands;
- [NJsonSchema](https://www.nuget.org/packages/NJsonSchema/) for DTO and parameter schemas.

## Design principles

- **Explicit exposure:** only annotated methods enter the catalog.
- **One source of truth:** MCP, CLI, schemas, and skill files derive from the same metadata.
- **Shared policy enforcement:** authentication, authorization, validation, and confirmation belong in the common invocation layer.
- **Safe protocol hosting:** MCP stdout is reserved for protocol messages; diagnostics go to stderr.
- **Agent-friendly contracts:** operations prefer simple DTOs and JSON-compatible values.
- **Token-efficient CLI output:** generated CLIs follow AXI conventions, including compact [TOON](https://toonformat.dev/) output, minimal default projections, explicit truncation, and actionable next-step guidance while retaining a stable JSON mode for interoperability.
- **Visible risk:** destructive operations are marked and require an appropriate confirmation policy.
- **Deterministic generation:** identical catalog input produces identical documentation and schemas.

## Development

The planned architecture, milestones, and open design decisions are documented in [DEVELOPMENT.md](DEVELOPMENT.md).

## Status

The core catalog, invocation pipeline, CLI/MCP adapters, skill generator, and the Hangfire/ASP.NET Core/native-MCP discovery satellites are implemented and tested; the next milestone is a trusted invocation-context contract so protected ASP.NET Core endpoints can be safely invoked instead of only cataloged. See the [open issues](https://github.com/sommmen/dotnet-agent-surface/issues) for planned work, and [CHANGELOG.md](CHANGELOG.md) for breaking changes and notable additions per preview version.

### Testing prerelease packages

The `publish` workflow automatically pushes `.nupkg` files to both NuGet.org (through trusted publishing) and GitHub Packages on every push to `main`, producing git-versioned prerelease packages such as `0.1.8-preview.g<commit>`. It can also be run manually (`workflow_dispatch`) from any branch; a manual run publishes to NuGet.org only when its `publish_nuget` input is selected, and a stable GitHub Release also publishes there.

To consume a preview from NuGet.org, no extra feed is needed: `dotnet add package DotNetAgentSurface.Mcp --prerelease`. Packages are `0.x` previews and may break between versions, so pin an exact version (see [CHANGELOG.md](CHANGELOG.md#versioning-and-breaking-changes-before-10)). To consume the same packages from GitHub Packages instead, add that feed. Use a GitHub personal access token with `read:packages` if the package is private:

```powershell
dotnet nuget add source https://nuget.pkg.github.com/sommmen/index.json `
  --name github-dotnet-agent-surface `
  --username YOUR_GITHUB_USERNAME `
  --password YOUR_GITHUB_TOKEN `
  --store-password-in-clear-text
```

Then reference the exact prerelease version in the consuming project. The publish workflow writes every package ID and computed version to its **Published preview packages** job summary; use that version rather than assuming an example version is current:

```xml
<PackageReference Include="DotNetAgentSurface.Core" Version="0.1.8-preview.g<commit>" />
<PackageReference Include="DotNetAgentSurface.Hangfire" Version="0.1.8-preview.g<commit>" />
```

Keep GitHub Packages scoped to this project's packages so other dependencies continue to resolve from nuget.org. Put credentials in a user-level NuGet configuration or a CI secret; never commit the token:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="github-dotnet-agent-surface" value="https://nuget.pkg.github.com/sommmen/index.json" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="github-dotnet-agent-surface">
      <package pattern="DotNetAgentSurface.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

### Hangfire integration

Install `DotNetAgentSurface.Hangfire` alongside `DotNetAgentSurface.Core` at the exact preview version shown by the publish workflow summary. The satellite targets `net10.0` and `netstandard2.0`, and currently references `Hangfire.Core` 1.8.25. Production applications choose and configure their supported Hangfire storage provider; this repository's `Hangfire.InMemory` dependency is only suitable for examples and tests.

The following composition keeps catalog construction storage-lazy. Configure SQL Server (or another supported provider) through configuration and secret management, not source code; its connection string is intentionally not shown here.

```csharp
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hangfire;
using Hangfire;
using Hangfire.SqlServer;

var connectionString = configuration.GetConnectionString("Hangfire")
    ?? throw new InvalidOperationException("The Hangfire connection string is required.");

var storage = new SqlServerStorage(connectionString);
var recurringJobs = new RecurringJobManager(storage);
var backgroundJobs = new BackgroundJobClient(storage);

var catalog = new OperationCatalogBuilder()
    .AddHangfireRecurringOperations(storage, recurringJobs, options =>
    {
        options.Category = "Operations";
        options.TriggerSafetyLevel = AgentSafetyLevel.Confirm;
    })
    .Build();

var invoker = new OperationInvoker(
    services,
    policies: [new DangerousOperationConfirmationPolicy()]);
```

Register the storage and server according to the selected provider's production guidance. Ensure workers listen to every queue used by the jobs you register, run sufficient server capacity for scheduled and enqueued work, and monitor the provider's persistent storage. `IRecurringJobManager` manages recurring definitions; `IBackgroundJobClient` is used by class-based job operations to enqueue one-off work.

`AddHangfireRecurringOperations(...)` adds exactly two stable operations: `list-recurring-hangfire` and `trigger-recurring-hangfire`. It does not open storage while building the catalog or generating a skill. The trigger accepts the actual recurring **`jobId`** at invocation time, so recurring IDs do not become generated command names. Generate/check the catalog skill offline with the normal skill-generator command after composition; only listing or triggering needs a reachable storage provider.

Attach `DangerousOperationConfirmationPolicy` to every CLI and MCP host. It never prompts: a `Confirm` operation requires CLI `--confirm`, and a `Dangerous` operation requires `--confirm --yes`. Missing or insufficient confirmation returns exit code 1 without binding input or contacting Hangfire. The complete CLI/MCP metadata examples and cancellation semantics are in [operation-confirmation.md](docs/development/operation-confirmation.md).

| Need | API | Why |
|---|---|---|
| List or trigger existing recurring definitions without rebuilding the catalog | `AddHangfireRecurringOperations(...)` | Primary recurring API; runtime storage access preserves stable operation names and generated skills. |
| Conventionally discover attributed `HangfireJob` subclasses and enqueue one-off work | `RegisterJobs<TJobBase>(...)` | Primary class-discovery API; conventional base type, execution method, options binding, and diagnostics. Returns the enqueued Hangfire job ID. |
| Discover every options-based `IHangfireJob<TOptions>` implementation across assemblies | `RegisterAllOptionsJobs(...)` | One-call alternative to one `RegisterJobs<TJobBase, TOptions>(...)` call per closed options family; newly added job/options pairs are discovered automatically. |
| Discover jobs by `[HangfireJob]` attribute instead of an interface, without touching a pre-existing job hierarchy's own interface list | `RegisterAttributeJobs(...)` | Structural (duck-typed) discovery for brownfield job base classes that already implement their own, unrelated marker interface; see below. |
| Control candidate types, method selection, argument binding, or generated metadata | `AddHangfireJobTypes(...)` | Advanced generic discovery API for exceptional integrations; not a recurring-job replacement. Returns the enqueued Hangfire job ID. |
| Enqueue a follow-up job that only runs once a known job ID succeeds, or look up any job's current status by ID | `AddHangfireJobStatusOperations(...)` | Adds the `continue-hangfire-job` and `get-hangfire-job-status` operations; independent of `RegisterJobs`/`AddHangfireJobTypes` and can be composed with either. |

For an options-based hierarchy with several closed `TOptions` types, use the scanning API instead of one explicit registration call per options family:

```csharp
var catalog = new OperationCatalogBuilder()
    .RegisterAllOptionsJobs(backgroundJobs, [typeof(MyOptionsJob).Assembly])
    .Build();
```

It discovers every concrete class that implements exactly one closed `IHangfireJob<TOptions>` interface, including `HangfireJobWithOptions<TOptions>` subclasses, and creates an operation with that options type as its input. A job implementing multiple closed options interfaces is reported as ambiguous and skipped; register that exceptional job with `RegisterJobs<TJobBase, TOptions>(...)` instead.

#### Attribute-based discovery for pre-existing job hierarchies

`RegisterJobs<TJobBase>(...)`/`RegisterAllOptionsJobs(...)` require the discovered type (or a shared base class) to implement `IHangfireJob`/`IHangfireJob<TOptions>` — pure nominal typing via `Type.IsAssignableFrom`. A production job base class often already implements its *own*, unrelated interface with the identical `ExecuteAsync(CancellationToken)`/`ExecuteAsync(TOptions, CancellationToken)` shape, and adding a dependency from that domain library onto this tooling package is undesirable. `[HangfireJob]` opts a type into discovery structurally instead, without requiring any interface at all:

```csharp
// A pre-existing, brownfield job base class — note it implements its own IExistingJob<TOptions>,
// not this package's IHangfireJob<TOptions>, and never references DotNetAgentSurface.Hangfire's
// job interfaces (the [HangfireJob] attribute is the only reference to this package).
[HangfireJob]
public abstract class ExistingJobBase<TOptions, TSelf> : IExistingJob<TOptions>
    where TSelf : ExistingJobBase<TOptions, TSelf>
{
    public async Task ExecuteAsync(TOptions options, CancellationToken cancellationToken) { /* ... */ }
}

var catalog = new OperationCatalogBuilder()
    .RegisterAttributeJobs(backgroundJobs, [typeof(MyExistingJob).Assembly])
    .Build();
```

`[HangfireJob]` is `Inherited`, so annotating a shared base class (as above) is enough to make every concrete subclass discoverable — annotate an individual concrete job type instead when there is no shared base class to mark. Discovery inspects every public `Execute`/`ExecuteAsync` method returning `Task`/`ValueTask`: a single `(CancellationToken)` parameter registers a parameterless job, and a single `(TOptions, CancellationToken)` pair registers an options-based job with `TOptions` inferred from the method's first parameter — no closed generic interface argument required. A type exposing more than one differently-shaped candidate (for example, both a parameterless and an options-based method) is skipped and reported as ambiguous; disambiguate it with `[HangfireJob(typeof(TOptions))]` or a `MethodSelector`. `RegisterAttributeWorkflowTests(services, assemblies, ...)` on `OperationCatalogBuilder` is the equivalent attribute-based entry point for direct, in-process workflow-test execution, mirroring `RegisterAttributeJobs` but invoking the job directly and capturing an `ILogger` transcript instead of enqueueing through `IBackgroundJobClient` — both are purely additive; existing `IHangfireJob`/`IHangfireJob<TOptions>`-based discovery is unaffected.

`RegisterJobs<TJobBase>(...)`, `RegisterAllOptionsJobs(...)`, `RegisterAttributeJobs(...)`, and `AddHangfireJobTypes(...)` register operations whose delegate returns the `string` job ID produced by `IBackgroundJobClient.Create(...)`, so invoking them yields a usable ID instead of `null`. Use that ID with `continue-hangfire-job` (as `parentJobId`) or `get-hangfire-job-status` (as `jobId`):


```csharp
using DotNetAgentSurface.Hangfire;

// HangfireJobStatusOperations.ForJob<TJob>() builds the continuation Job via the same
// convention-based method discovery RegisterJobs<TJobBase>() uses internally (public
// Execute/ExecuteAsync method, by name), instead of requiring GetMethod(...) plus a
// null-coalescing throw at every call site. Use the ForJob<TJob, TOptions>(options) overload
// for jobs whose execution method also takes an options argument.
var continuationJob = HangfireJobStatusOperations.ForJob<MyFollowUpJob>();

var catalog = new OperationCatalogBuilder()
    .AddHangfireJobTypes(backgroundJobs, options => { /* ... */ })
    .AddHangfireJobStatusOperations(backgroundJobs, storage, continuationJob, options =>
    {
        options.DashboardBaseUrl = "https://ops.example.com/hangfire";
    })
    .Build();
```

If a CLI needs to expose more than one continuation target, call `AddHangfireJobStatusOperations` once per target and give each a distinct `ContinuationOperationName` (every operation in a catalog must have a unique name, so registering the default `continue-hangfire-job` name twice throws when the catalog is built). Only the first call needs `get-hangfire-job-status` — set `StatusOperationName = null` on later calls to skip re-adding it, since a single status-lookup operation already works for any job ID regardless of which call created it:

```csharp
var catalog = new OperationCatalogBuilder()
    .AddHangfireJobStatusOperations(backgroundJobs, storage, HangfireJobStatusOperations.ForJob<SendReportJob>(), options =>
    {
        options.ContinuationOperationName = "continue-with-report-job";
    })
    .AddHangfireJobStatusOperations(backgroundJobs, storage, HangfireJobStatusOperations.ForJob<PurgeCacheJob, PurgeCacheOptions>(new PurgeCacheOptions(30)), options =>
    {
        options.ContinuationOperationName = "continue-with-purge-cache-job";
        options.StatusOperationName = null;
    })
    .Build();
```

`continue-hangfire-job` defaults to `AgentSafetyLevel.Confirm` (it enqueues new work) and `get-hangfire-job-status` defaults to `AgentSafetyLevel.Safe` (it only reads storage). `get-hangfire-job-status` returns `null` when the supplied job ID is unknown to Hangfire storage, and includes a dashboard URL only when `DashboardBaseUrl` is configured — Hangfire's dashboard does not expose its own mounted base path at runtime, so callers must supply it.

For migration from the removed eager `AddHangfireRecurringJobs(...)` API, including category/path changes and generated-skill behavior, see [hangfire-recurring-migration.md](docs/development/hangfire-recurring-migration.md).

#### SQL Server compatibility suite (opt-in)

`tests\DotNetAgentSurface.Hangfire.Tests\` is fully offline and never touches a database; it runs in every default `dotnet test` invocation, including CI. A separate, opt-in project, `tests\DotNetAgentSurface.Hangfire.SqlServer.Tests\`, exercises `AddHangfireRecurringOperations(...)` against a real `Hangfire.SqlServer` (1.8.25, matching this repository's `Hangfire.Core` pin) storage provider to cover recurring listing, triggering, and Hangfire/storage error translation on a supported provider — not just `Hangfire.InMemory`.

The suite is disabled by default and requires no committed credentials:

- It uses [Testcontainers.MsSql](https://dotnet.testcontainers.org/modules/mssql/) to provision a throwaway, ephemeral SQL Server container (`mcr.microsoft.com/mssql/server:2022-latest` by default) with an auto-generated connection string — there is never a connection string or password to configure or commit.
- Tests use `[SkippableFact]` (via `Xunit.SkippableFact`) and report as **Skipped** (not Failed) when the suite is not opted in, so it never breaks `dotnet test DotNetAgentSurface.slnx` or CI.
- If the suite is opted in but Docker is not available or fails to start the container, it fails closed to a clean skip rather than a hard test failure.

To run it locally:

1. Ensure Docker is installed and running.
2. Set the opt-in environment variable and run the project directly:

   ```powershell
   $env:DOTNETAGENTSURFACE_HANGFIRE_SQLSERVER_TESTS = "1"
   dotnet test tests\DotNetAgentSurface.Hangfire.SqlServer.Tests\DotNetAgentSurface.Hangfire.SqlServer.Tests.csproj
   ```

Without Docker or the environment variable, the project still builds and its tests report as skipped — this is expected and by design, both locally and in this repository's default CI workflow (which does not set the variable and has no Docker-backed SQL Server provisioned).

To pin the container to a specific image tag (e.g. a fixed cumulative-update build) instead of the floating `2022-latest` default, set `DOTNETAGENTSURFACE_HANGFIRE_SQLSERVER_IMAGE` before running the suite, for example:

```powershell
$env:DOTNETAGENTSURFACE_HANGFIRE_SQLSERVER_IMAGE = "mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04"
```

### Local package workflow

To try an unreleased change (or iterate on this repository against a real consumer) without waiting on CI or GitHub Packages, pack straight to a local folder and point the consuming project's restore at that folder instead. No GitHub account, personal access token, or network access is required.

1. **Pack the libraries you need** from this repository into a local folder (any empty folder works as a NuGet feed):

   ```powershell
   dotnet pack DotNetAgentSurface.slnx -c Release -o C:\local-nuget-feed
   ```

   Pack a single project instead if you only changed one library, for example `dotnet pack src\DotNetAgentSurface.Hangfire\DotNetAgentSurface.Hangfire.csproj -c Release -o C:\local-nuget-feed`. Each run produces version-stamped `.nupkg`/`.snupkg` files named `DotNetAgentSurface.<Project>.<version>.nupkg`; re-running `dotnet pack` after further edits overwrites files with the same version, so bump the commit (any new commit changes the Nerdbank.GitVersioning-computed height/hash) or pass `-p:VersionSuffix=...` if NuGet's local cache serves a stale copy (see Troubleshooting below).

2. **Point the consuming project at that folder.** Either add it as a NuGet source, or (recommended for a scratch/throwaway consumer) add a `nuget.config` next to the consuming project's solution:

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <configuration>
     <packageSources>
       <clear />
       <add key="local-dotnet-agent-surface" value="C:\local-nuget-feed" />
       <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
     </packageSources>
     <!-- Restrict the local feed to this package family so it cannot shadow unrelated
          packages that also resolve from nuget.org. Remove if you also use the local
          feed for other experimental packages. -->
     <packageSourceMapping>
       <packageSource key="local-dotnet-agent-surface">
         <package pattern="DotNetAgentSurface.*" />
       </packageSource>
       <packageSource key="nuget.org">
         <package pattern="*" />
       </packageSource>
     </packageSourceMapping>
   </configuration>
   ```

   Alternatively, without a `nuget.config` file, register the folder as a machine/user-level source:

   ```powershell
   dotnet nuget add source C:\local-nuget-feed --name local-dotnet-agent-surface
   ```

3. **Discover the version to pin** by listing the folder or reading the pack output — `dotnet pack` prints the exact `.nupkg` filename, and [`version.json`](version.json) shows the Nerdbank.GitVersioning configuration (major.minor plus a `-preview` prerelease tag) that determines the computed prerelease identifier for the current commit:

   ```powershell
   Get-ChildItem C:\local-nuget-feed\DotNetAgentSurface.Core.*.nupkg
   ```

4. **Reference the exact local version** in the consuming project, matching whatever `dotnet pack` produced (for example `0.1.14-preview.g<commit>`, or a plain `0.1.14-preview` if built from a tagged commit):

   ```xml
   <PackageReference Include="DotNetAgentSurface.Core" Version="0.1.14-preview.g<commit>" />
   ```

5. **Restore** as usual (`dotnet restore` or an IDE restore). NuGet resolves `DotNetAgentSurface.*` from the local folder feed per the source mapping above, and everything else from `nuget.org`.

**Cleanup and troubleshooting:**

- Delete the local feed folder (`Remove-Item -Recurse C:\local-nuget-feed`) and remove the registered source (`dotnet nuget remove source local-dotnet-agent-surface`) once you are done experimenting; neither step touches this repository or any published feed.
- If a restore keeps resolving an older package despite a newer local pack, clear NuGet's global package cache for the affected package/version: `dotnet nuget locals http-cache --clear` and `dotnet nuget locals global-packages --list` (delete the specific `dotnetagentsurface.*` subfolder under the reported path, or bump the version so it no longer collides).
- If restore reports the package cannot be found, confirm the folder path in `nuget.config`/`dotnet nuget list source` is correct and that the `.nupkg` file actually exists there (a relative path is resolved relative to the `nuget.config` file, not the current directory).
- If package source mapping rejects the local feed for a `DotNetAgentSurface.*` package, double-check the `<package pattern="DotNetAgentSurface.*" />` entry — package source mapping is strict once any mapping exists in scope, so every source that should serve a given package needs an explicit pattern.

## License

[MIT](LICENSE).
