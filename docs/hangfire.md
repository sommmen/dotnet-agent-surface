# Hangfire integration

How to expose Hangfire recurring and class-based jobs as agent operations with `DotNetAgentSurface.Hangfire`. Back to the [README](../README.md).

Install `DotNetAgentSurface.Hangfire` alongside `DotNetAgentSurface.Core` at the exact preview version shown by the publish workflow summary. The satellite targets `net10.0` and `netstandard2.0`, and depends on `Hangfire.Core` 1.8.0 or later, so your application picks the Hangfire version. Production applications choose and configure their supported Hangfire storage provider; this repository's `Hangfire.InMemory` dependency is only suitable for examples and tests.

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

Attach `DangerousOperationConfirmationPolicy` to every CLI and MCP host. It never prompts: a `Confirm` operation requires CLI `--confirm`, and a `Dangerous` operation requires `--confirm --yes`. Missing or insufficient confirmation returns exit code 1 without binding input or contacting Hangfire. The complete CLI/MCP metadata examples and cancellation semantics are in [operation-confirmation.md](development/operation-confirmation.md).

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

## Attribute-based discovery for pre-existing job hierarchies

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

For migration from the removed eager `AddHangfireRecurringJobs(...)` API, including category/path changes and generated-skill behavior, see [hangfire-recurring-migration.md](development/hangfire-recurring-migration.md).

## Running every job of your own base types in-process

`RegisterDerivedWorkflowTests` builds a job-runner CLI or MCP server straight from an existing job hierarchy. It needs no marker attribute or interface on your job types. You pass the base types, and every concrete, closed class that derives from one of them becomes an operation. Open generic definitions such as `typeof(JobBase<>)` work, and so do closed classes and interfaces. The job runs in-process and its `ILogger` output is returned as the transcript. Nothing is enqueued and no Hangfire server is started.

```csharp
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hangfire;

var services = new Lazy<IServiceProvider>(() => BuildAppServices()); // the real application graph

var catalog = new OperationCatalogBuilder()
    .RegisterDerivedWorkflowTests(
        () => services.Value,
        [typeof(IndexProductsJob).Assembly],
        [typeof(JobBase<>), typeof(JobBase<,>)],
        options => options.Category = "jobs")
    .Build();

return await AgentSurfaceCliHost.RunAsync(args, catalog, () => services.Value, options => options.DisposeServices = false);
```

`AgentSurfaceCliHost.RunAsync` (package `DotNetAgentSurface.Hosting`) gives TOON output by default with the `--output`, `--fields` and `--full` options, keeps host console output off standard output, and dispatches `generate`, `check` and `skill`. Hand-building an `OperationCommandLineAdapter` without a renderer prints raw JSON instead.

- **Execution method.** The operation calls the one public `Execute`/`ExecuteAsync` method shaped `(CancellationToken)` or `(TOptions, CancellationToken)`. It ignores non-public overloads, such as a `protected abstract ExecuteAsync(JobContext, CancellationToken)` that subclasses implement. For a different entry point, set `MethodSelector`, for example `options.MethodSelector = type => type.GetMethod("Run")`. The selected method can have any name. It must be public and return `Task` or `ValueTask`, and its parameters must be a `CancellationToken` plus at most one options parameter, in either order, such as `Run(CancellationToken, TOptions?)`. Operation names are kebab-cased type names (`IndexProductsJob` becomes `index-products-job`). Abstract and open generic types are skipped.
- **Options become flags.** Each constructor parameter, public settable property and public writable field of `TOptions` becomes its own input. `record StoreOptions(Guid StoreId, bool DryRun = true)` gives `--store-id <guid>` and `--dry-run`, and the MCP input schema is flat in the same way. A missing required member is a usage error (exit 2). A member is required when:
  - it is a constructor parameter that is non-nullable and has no default value;
  - it is marked `required` or `[Required]`;
  - it is a non-nullable reference type left `null`;
  - it is a `Guid` left at `Guid.Empty`.

  Other value types at their zero value, such as `int Attempt` at `0`, stay optional. An options type with no members to expand keeps one JSON-valued `--workflow-options` input. An expanded options type can also be passed whole as one JSON object, such as `--workflow-options '{"storeId":"...","dryRun":false}'` (`@file` and `-` work); explicit member flags win over it.
- **Descriptions.** By default an operation is described as `Runs <job type> directly and captures its log transcript.`. Set `DescriptionFactory` to use your own text. `options.DescriptionFactory = XmlOperationDocumentationSource.ProbeAppBaseDirectory().GetSummary` uses each job class's XML `<summary>`, which needs `<GenerateDocumentationFile>true</GenerateDocumentationFile>` in the jobs' project. Jobs without a summary keep the default text.
- **Lazy services.** The factory runs once, on the first job run. `--help` and `skill generate` never build the service graph.
- **One scope per run.** Each run creates an `AsyncServiceScope` from the provider's `IServiceScopeFactory` and resolves the job from it, so scoped services such as an EF Core `DbContext` work under `ValidateScopes`. The scope is disposed when the run ends. On top of the scope, each run supplies a synthesized `PerformContext` (Hangfire.Console `WriteLine` and `WriteProgressBar` work on it), `IJobCancellationToken`, `ILogger<T>` and `ILoggerFactory`.
- **Failure exits 1.** When the run does not succeed, the operation throws `HangfireWorkflowTestFailedException`. Its message lists the status, elapsed time, error, any progress and the transcript, and the CLI writes it to standard error and exits 1. A successful run returns `HangfireWorkflowTestResult`, whose `Status` serializes as text.
- **Progress bars.** When the host also references Hangfire.Console, `HangfireWorkflowTestResult.Progress` lists one `HangfireWorkflowProgressEntry` (`Name`, `Value`, `Updates`) per `WriteProgressBar` bar the job wrote: the bar's name (`bar-<id>` when it has none), its final percentage from 0 to 100, and how often it was set. It sits before `Transcript` and renders as a three-column TOON table or a JSON array of objects. It is read after the run ends, so a failed or timed-out run still reports the progress reached. The library has no package reference to Hangfire.Console. It detects the assembly at run time and reads its internal storage layout by reflection. The layout is the one in Hangfire.Console 1.4.3 and the `IdentityStream.Hangfire.Console` 2.0.0 fork. Both ship the same internal types, so the console context has to come from the assembly the job is compiled against; otherwise every console call throws `InvalidCastException`. The library therefore picks the console assembly that the job type or one of its base types references, preferring `IdentityStream.Hangfire.Console`. Set `ConsoleAssemblyName` to choose it yourself. When no compatible assembly is found, `Progress` is empty, the job's console calls do nothing and the run behaves as before. Limits: Hangfire.Console stores only a percentage per update, so current and total counts are not exposed; intermediate values are not kept; and plain `WriteLine` text is not part of `Transcript`, which stays `ILogger` output only.
- **Transcript as entries.** `HangfireWorkflowTestResult.Transcript` is a list of `HangfireWorkflowTranscriptEntry` (`Timestamp`, `Level`, `Category`, `Message`), and it is the last member. TOON shows it as a table with one row per log entry, and `--output json` as an array of objects. `TranscriptText` returns the whole transcript as one string, one line per entry.

`ExpandOptions` and `FailOnUnsuccessful` on `HangfireWorkflowTestRegistrationOptions` default to `true` for this method only. Set them to `false` in `configure` to get one JSON-valued `--workflow-options` input and a returned result instead. The other workflow-test registration methods keep `false` as their default, but you can opt them in with the same two properties.

## Running recurring job registrations in-process

`RegisterRecurringJobRuns` turns the host's recurring-job registration code into one operation per recurring job. The operation runs the job in-process with the arguments the registration supplied, the way the recurring trigger would.

```csharp
var catalog = new OperationCatalogBuilder()
    .RegisterRecurringJobRuns(() => services.Value, manager => RecurringJobs.Register(manager))
    .Build();
```

The callback receives a recording `IRecurringJobManager`, so nothing is written to Hangfire storage. Registrations made through the static `RecurringJob` class are not seen; pass them through the `IRecurringJobManager` instead. Operation names are the kebab-cased recurring job ids (`Sync EU:Weekly` becomes `sync-eu-weekly`), and the operations take no inputs. At run time, `PerformContext`, `IJobCancellationToken` and `CancellationToken` arguments are replaced with the run's own, as Hangfire does. Services, transcript, progress and failure handling work as in `RegisterDerivedWorkflowTests`. `FailOnUnsuccessful` defaults to `true`, and the default category is `Hangfire recurring jobs`.

Underneath, options expansion is a Core feature. `OperationRegistrationOptions.ExpandedParameters` names the parameter-object parameters of any delegate registration to flatten this way, and `OperationParameterDescriptor.ExpandedFrom` tells you which parameter an input came from.

## SQL Server compatibility suite (opt-in)

`tests\DotNetAgentSurface.Hangfire.Tests.Unit\` is fully offline and never touches a database; it runs in every default `dotnet test` invocation, including CI. A separate, opt-in project, `tests\DotNetAgentSurface.Hangfire.SqlServer.Tests.Integration\`, exercises `AddHangfireRecurringOperations(...)` against a real `Hangfire.SqlServer` (1.8.25, matching this repository's `Hangfire.Core` pin) storage provider to cover recurring listing, triggering, and Hangfire/storage error translation on a supported provider — not just `Hangfire.InMemory`.

The suite is disabled by default and requires no committed credentials:

- It uses [Testcontainers.MsSql](https://dotnet.testcontainers.org/modules/mssql/) to provision a throwaway, ephemeral SQL Server container (`mcr.microsoft.com/mssql/server:2022-latest` by default) with an auto-generated connection string — there is never a connection string or password to configure or commit.
- Tests use `[SkippableFact]` (via `Xunit.SkippableFact`) and report as **Skipped** (not Failed) when the suite is not opted in, so it never breaks `dotnet test DotNetAgentSurface.slnx` or CI.
- If the suite is opted in but Docker is not available or fails to start the container, it fails closed to a clean skip rather than a hard test failure.

To run it locally:

1. Ensure Docker is installed and running.
2. Set the opt-in environment variable and run the project directly:

   ```powershell
   $env:DOTNETAGENTSURFACE_HANGFIRE_SQLSERVER_TESTS = "1"
   dotnet test tests\DotNetAgentSurface.Hangfire.SqlServer.Tests.Integration\DotNetAgentSurface.Hangfire.SqlServer.Tests.Integration.csproj
   ```

Without Docker or the environment variable, the project still builds and its tests report as skipped — this is expected and by design, both locally and in this repository's default CI workflow (which does not set the variable and has no Docker-backed SQL Server provisioned).

To pin the container to a specific image tag (e.g. a fixed cumulative-update build) instead of the floating `2022-latest` default, set `DOTNETAGENTSURFACE_HANGFIRE_SQLSERVER_IMAGE` before running the suite, for example:

```powershell
$env:DOTNETAGENTSURFACE_HANGFIRE_SQLSERVER_IMAGE = "mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04"
```
