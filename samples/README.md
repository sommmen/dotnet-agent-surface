# Samples

Runnable hosts that expose one task-tracker service, a Hangfire composition and
an ASP.NET Core API through the MCP, CLI and skill surfaces of
DotNetAgentSurface, without duplicating any operation definitions.

## Prerequisites

- The .NET SDK pinned in [`global.json`](../global.json). The `LegacyDesktop`
  sample targets `net472` and runs on Windows only.
- No credentials or external services: every sample uses in-memory state
  (SQL Server for Hangfire is an optional edit described below).

## Quick start

From the repository root:

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples.Cli -- tasks add-task --title "Write docs"
```

```text
Id: 1
Title: Write docs
Notes: null
IsCompleted: false
```

## Sample table

Commands are relative to the repository root and prefixed with
`dotnet run --project samples/<Sample> --`; the project name drops the
`DotNetAgentSurface.Samples.` prefix. State is in memory, so it does not carry
over between processes.

| Sample | Command | Shows | Needs |
| --- | --- | --- | --- |
| `Cli` | `tasks list-tasks` | Operation catalog executed by `OperationCommandLineAdapter` | nothing |
| `Cli` | `tasks add-task --title "Write docs"` | A required and an optional parameter | nothing |
| `Cli` | `tasks complete-task --id 1` | Operation with an id parameter | task 1 in the same process; a one-shot CLI process starts empty, so use an MCP host for multi-step flows |
| `Cli` | `tasks remove-task --id 1` | A `Dangerous` operation (no policy registered, so no gate) | task 1 in the same process (see above) |
| `Cli` | `generate --output skill` | Writing `SKILL.md`, `commands.md` and `schemas.json` | nothing |
| `Cli` | `check --output skill` | Drift check of the checked-in skill, for CI | nothing |
| `Mcp` | (none; stdio JSON-RPC) | The catalog as an MCP server on the SDK host builder | an MCP client |
| `CliAndMcp` | (none) or `mcp` | One executable serving the MCP stdio server | an MCP client |
| `CliAndMcp` | `cli tasks add-task --title "Write docs"` | The CLI surface of the same composition | nothing |
| `CliAndMcp` | `cli --audit-name nightly reports export-report --lines 3` | A global option injected into an operation, and a `string` result printed verbatim | nothing |
| `CliAndMcp` | `version` | A host-owned verb | nothing |
| `CliAndMcp` | `cli skill generate --out-dir skill` / `cli skill check --out-dir skill` | Skill generation and drift check built into the host | nothing |
| `Hangfire.Cli` | `Hangfire list-recurring-hangfire` | Stable recurring-job listing over in-memory storage | nothing |
| `Hangfire.Cli` | `Hangfire trigger-recurring-hangfire --jobId nightly-cleanup` | Fail-closed confirmation: denied, exit 1 | nothing |
| `Hangfire.Cli` | `Hangfire trigger-recurring-hangfire --jobId nightly-cleanup --confirm` | The same trigger once confirmed | nothing |
| `Hangfire.Cli` | `generate --output skill` / `check --output skill` | Offline skill snapshot without storage | nothing |
| `Hangfire.Cli` | `Hangfire workflow tests damage-sync-job --workflowOptions '{"tillAgo":"00:15:00"}' --confirm --yes` | Running a job directly and capturing its log transcript | nothing |
| `Hangfire` | (none) | Recurring, ad-hoc and attributed Hangfire job discovery, printed as a walkthrough | nothing |
| `LegacyDesktop` | `greetings greet --name "Ada" --honorific "Dr."` | `Core` and `CommandLine` on real .NET Framework (`netstandard2.0` build) | Windows with the `net472` targeting pack |
| `AspNetCore` | (none; starts a web host) | The catalog over `GET/POST /operations` plus API Explorer discovery | an HTTP client |
| `SignalR` | (none; starts a web host) | The four `send-signalr-*` operations through `POST /operations/{name}` | an HTTP client, a SignalR client |

`TaskTracker` is the shared service library and has no entry point.

Where next: the [root README](../README.md), the [development guide](../DEVELOPMENT.md)
and the [CLI adapter design](../docs/development/cli-adapter.md).

## Projects
- **DotNetAgentSurface.Samples.TaskTracker** — a small in-memory task tracker
  service annotated with `[AgentOperation]`. This is the single source of
  truth for the sample's behavior; it has no knowledge of the CLI or MCP
  adapters.
- **DotNetAgentSurface.Samples.Cli** (`tasktracker-cli`) — discovers the
  `TaskTrackerService` operation catalog and executes a single command per
  process invocation via `OperationCommandLineAdapter`.
- **DotNetAgentSurface.Samples.Mcp** (`tasktracker-mcp`) — discovers the same
  catalog and exposes it as an MCP server over stdio through the SDK host builder (`AddMcpServer().WithStdioServerTransport().WithOperations(...)`); `DotNetAgentSurface.Samples.CliAndMcp` still shows the zero-DI `McpOperationServer`.
- **DotNetAgentSurface.Samples.CliAndMcp** (`tasktracker`) — a single
  executable that serves both surfaces through `AgentSurfaceApplication` over
  `Microsoft.Extensions.Hosting` with real dependency injection: no verb runs the
  MCP stdio server, `cli <operation>` runs the CLI. See "Running the combined
  CLI+MCP sample" below.
- **DotNetAgentSurface.Samples.LegacyDesktop** (`legacy-desktop-cli`) — a
  separate, self-contained sample that targets `net472` instead of `net10.0`
  to demonstrate `DotNetAgentSurface.Core` and `DotNetAgentSurface.CommandLine`
  running on real .NET Framework, consuming their `netstandard2.0` build. See
  the "Legacy .NET Framework sample" section below.
- **DotNetAgentSurface.Samples.AspNetCore** — a modern minimal API host that
  exposes the same `TaskTrackerService` catalog through HTTP, combined with
  its own Minimal API routes discovered through the ApiExplorer satellite
  (`DotNetAgentSurface.AspNetCore`). It uses ASP.NET Core dependency
  injection and delegates discovery and invocation to `OperationCatalog` and
  `OperationInvoker`.
- **DotNetAgentSurface.Samples.SignalR** — a hosted SignalR sample that maps
  `NotificationsHub` at `/notifications` and exposes the four stable
  server-to-client send operations through HTTP at `/operations/{name}`. It
  demonstrates the `IHubContext<NotificationsHub>` composition boundary and
  keeps the confirmation policy explicit for demonstration purposes.
- **DotNetAgentSurface.Samples.Hangfire** (`hangfire-sample`) — a
  self-contained console sample (using `Hangfire.InMemory`, no external
  backend required) that registers two Hangfire recurring jobs and catalogs
  two stable operations (`list-recurring-hangfire`,
  `trigger-recurring-hangfire`) through the `DotNetAgentSurface.Hangfire`
  discovery satellite, plus predicate-based ad-hoc job discovery
  (`AddHangfireJobTypes`) and attributed base-class job discovery
  (`RegisterJobs<TJobBase>()` / `RegisterJobs<TJobBase, TOptions>()`), then
  invokes them as agent operations. Because it deliberately demonstrates all
  four Hangfire discovery satellites side by side, its `Program.cs` is
  several hundred lines — a real consumer wiring up that many satellites
  plus its own custom operations should expect a similarly sized
  composition root. `DotNetAgentSurface.Samples.Hangfire.Cli` (below) is the
  representative size for a CLI that only needs one satellite: its
  `Program.cs` is ~50 lines end to end, most of which is composition-root
  boilerplate shared by every sample CLI in this repository, not
  Hangfire-specific. It also registers a `DamageSyncJob` example through
  `RegisterWorkflowTests<TJobBase, TOptions>` so an agent can run a job
  directly and capture its full `ILogger` transcript — see "Running a
  Hangfire job directly and capturing its log transcript" below.

### Running the SignalR sample

Start the hosted sample:

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples.SignalR
```

Connect a SignalR client to `http://localhost:<port>/notifications`, then use
an HTTP client to send a named client method. For example, this sends a
`notification` invocation to every connected client:

```powershell
Invoke-RestMethod -Method Post "http://localhost:<port>/operations/send-signalr-all" -ContentType "application/json" -Body '{"methodName":"notification","arguments":[{"text":"Maintenance begins soon"}]}'
```

The other endpoints are `send-signalr-group`, `send-signalr-user`, and
`send-signalr-client`; add `groupName`, `userId`, or `connectionId`,
respectively, to the JSON body. These operations report only SignalR's
acceptance of the outbound send. They do not enumerate clients, wait for a
client acknowledgement, or override host authorization requirements.

Each host process starts with an empty, in-memory task list (there is no
persistence layer), so state does not carry over between separate CLI
invocations. Run multiple operations in the same process (e.g. through the
MCP host, which stays alive) to see state changes reflected.

## Generating a CLI skill file

`DotNetAgentSurface.Samples.Cli` is the complete CLI skill-generation sample.
It derives its command catalog from `TaskTrackerService` and supplies explicit
skill metadata, so the checked-in skill documents the actual
`tasktracker-cli` executable rather than the output-folder name. The generated
files include the concise agent entry point, a detailed operation reference,
and machine-readable parameter schemas:

- [`SKILL.md`](DotNetAgentSurface.Samples.Cli/skill/SKILL.md) — instructions,
  command index, and representative invocations for an agent.
- [`commands.md`](DotNetAgentSurface.Samples.Cli/skill/references/commands.md)
  — generated operation commentary, parameters, idempotency, safety level,
  and operation examples.
- [`schemas.json`](DotNetAgentSurface.Samples.Cli/skill/references/schemas.json)
  — generated JSON schemas for programmatic consumers.

Regenerate these committed artifacts from the repository root after changing
an `[AgentOperation]` declaration:

```powershell
# Write the generated skill files included with this sample.
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- generate --output samples\DotNetAgentSurface.Samples.Cli\skill

# Fail when the checked-in files drift from the operation catalog; suitable for CI.
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- check --output samples\DotNetAgentSurface.Samples.Cli\skill
```

The generated reference makes `remove-task` visibly `Dangerous`, but the
current output does not state the CLI's exact non-interactive confirmation
syntax; agents must still follow the host's confirmation policy. The
example's state is also process-local, so separate CLI commands cannot form a
persisted create/list/complete workflow. Finally, generation and drift checks
are explicit commands: there is no built-in MSBuild target or install command
to copy a generated skill into an agent-specific skills directory. A consumer
should add the `check` invocation to its own CI and choose its agent's skill
installation location.

## Running the ASP.NET Core sample

```powershell
dotnet run --project samples\DotNetAgentSurface.Samples.AspNetCore
```

The app listens on the URLs printed at startup. Its HTTP surface includes:

- `GET /operations` — lists the catalog's operation metadata.
- `GET /operations/{name}` — gets metadata for one operation, such as
  `/operations/add-task`.
- `POST /operations/{name}` — invokes an operation with a JSON object whose
  properties map to its parameters.

For example, once the app is running:

```powershell
Invoke-RestMethod http://localhost:5000/operations
Invoke-RestMethod http://localhost:5000/operations/add-task -Method Post -ContentType 'application/json' -Body '{"title":"Write docs"}'
Invoke-RestMethod http://localhost:5000/operations/list-tasks -Method Post -ContentType 'application/json' -Body '{}'
```

### ApiExplorer-discovered demo endpoints

The sample also maps two of its own Minimal API routes — `GET /demo/ping`
(anonymous) and `GET /demo/secret` (`RequireAuthorization()`) — purely to
demonstrate the ApiExplorer discovery satellite (`AddFromApiExplorer`). Both
show up in the catalog alongside the `TaskTrackerService` operations:

```powershell
Invoke-RestMethod http://localhost:5000/operations/aspnet_get_demo_ping -Method Post -ContentType 'application/json' -Body '{}'
# => { "message": "pong" }

Invoke-RestMethod http://localhost:5000/operations/aspnet_get_demo_secret -Method Post -ContentType 'application/json' -Body '{}'
# => HTTP 400: the operation is cataloged but invocation is denied by default
#    because the Core invocation pipeline does not yet forward an
#    authenticated caller context (see work item 23 in development.md).
```

`aspnet_get_demo_secret` is discoverable — its metadata (including its
authorization requirement) is visible via `GET /operations/aspnet_get_demo_secret`
— but it can never be executed through the catalog until that authorization
contract exists. This is intentional deny-by-default behavior, not a bug.

## Running the CLI sample

```powershell
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- --help
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- tasks add-task --title "Write docs"
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- tasks list-tasks
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- tasks complete-task --id 1
dotnet run --project samples\DotNetAgentSurface.Samples.Cli -- tasks remove-task --id 1
```

`remove-task` is marked `AgentSafetyLevel.Dangerous` while the other operations
are marked `Safe`; the generated MCP tool annotations (`destructiveHint`,
`readOnlyHint`) reflect this metadata. The sample hosts do not register an
`IOperationInvocationPolicy`, so `remove-task` currently executes without a
confirmation gate — see `AdapterPolicyEquivalenceTests` in
`DotNetAgentSurface.Core.Tests.Unit` for how a `DangerousOperationConfirmationPolicy`
can be layered into the `OperationInvoker` to enforce identical
confirmation/denial behavior across the CLI and MCP adapters.

## Running the MCP sample

```powershell
dotnet run --project samples\DotNetAgentSurface.Samples.Mcp
```

The process communicates over stdio using JSON-RPC (MCP protocol). It does not
write anything other than protocol messages to stdout, so it can be wired
directly into any MCP-compatible client. For example, after sending an
`initialize` request and an `initialized` notification, a `tools/list` request
returns the four operations above with their generated JSON schemas and safety
annotations.

## Running the combined CLI+MCP sample

`DotNetAgentSurface.Samples.Cli` and `DotNetAgentSurface.Samples.Mcp` are
separate executables, which can make it look like a host has to pick one
surface or the other. `DotNetAgentSurface.Samples.CliAndMcp` uses
`AgentSurfaceApplication` (`DotNetAgentSurface.Hosting`) to serve both from one
executable and one dependency-injection composition: the services, the
operation catalog and the `--audit-name` global option are declared once.

```powershell
# MCP mode (default) - stdio JSON-RPC server
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- mcp

# CLI mode - the "cli" verb
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- cli --help
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- cli tasks add-task --title "Write docs"
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- cli --audit-name nightly reports export-report --lines 3

# Host-owned verb and skill generation
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- version
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- cli skill generate --out-dir skill
dotnet run --project samples\DotNetAgentSurface.Samples.CliAndMcp -- cli skill check --out-dir skill
```

The two modes are never active in the same process: MCP's stdio transport
reserves stdout for JSON-RPC traffic. In CLI mode stdout carries only the
result (a `string` result such as `export-report` is written byte for byte),
errors and logging go to stderr, hosted services are not started, and the exit
code is 0, 1 (operation failure), 2 (usage error) or 130 (cancelled).
`load-context` is declared `Surfaces = AgentSurfaces.Mcp`, so it is listed over
MCP and hidden from the CLI. The `DotNetAgentSurface.Hosting.Tests.Integration` project
runs this sample end to end to verify those guarantees. Task state does not
persist across CLI invocations.

## Running the offline Hangfire CLI composition sample

```powershell
# List the current in-memory recurring jobs.
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- Hangfire list-recurring-hangfire

# Denied without a prompt; exits 1 and schedules nothing.
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- Hangfire trigger-recurring-hangfire --jobId nightly-cleanup

# Approved by the shared fail-closed confirmation policy.
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- Hangfire trigger-recurring-hangfire --jobId nightly-cleanup --confirm

# Generate and verify a checked-in-or-CI skill snapshot without connecting to external storage.
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- generate --output skill
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- check --output skill
```

`DotNetAgentSurface.Samples.Hangfire.Cli` is a complete composition example:
it creates `Hangfire.InMemory` storage, registers stable recurring operations,
attaches `DangerousOperationConfirmationPolicy` to the same `OperationInvoker`
used by the CLI, and dispatches `generate`/`check` before generated operation
commands. Every invocation starts with fresh in-memory jobs, so triggering
returns Hangfire's configured-storage acknowledgement; it intentionally does
not claim that a background worker completed the job. It requires no credentials
or external services. For SQL Server, move only the connection string and
storage wiring to configuration—never put a credential in source.

See the [recurring-job migration guide](../docs/development/hangfire-recurring-migration.md)
and [non-interactive confirmation contract](../docs/development/operation-confirmation.md)
for the consumer contract demonstrated here.

## Running a Hangfire job directly and capturing its log transcript

`RegisterWorkflowTests<TJobBase>()` / `RegisterWorkflowTests<TJobBase, TOptions>()`
(in `DotNetAgentSurface.Hangfire`) let an agent run one class-based job directly —
no `BackgroundJobServer`, no configured storage, no full host app — and get back
its complete `ILogger` transcript as the operation result. This is the feature
this section demonstrates via the sample's `DamageSyncJob`, a stand-in for a
real, larger sync job (e.g. a "sync everything changed in the last N minutes"
job):

```powershell
# Discover the generated per-job operation (nested under "Hangfire workflow tests").
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- Hangfire workflow tests --help

# Run it directly. Options are bound as a single JSON object matching the job's
# options record — here, WorkflowJobOptions(TimeSpan TillAgo).
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire.Cli -- `
  Hangfire workflow tests damage-sync-job `
  --workflowOptions '{"tillAgo":"00:15:00"}' `
  --confirm --yes
```

The result is a JSON `HangfireWorkflowTestResult` with the job's full log
transcript inline (`Transcript`), how it ended (`Status`: `Succeeded`,
`Failed`, `TimedOut`, or `Cancelled`), elapsed time, and — when
`options.ArtifactDirectory` is configured (see `Program.cs`) — a path to the
same transcript persisted as a `.log` file, so it can be retrieved as an
artifact after the process exits (e.g. from CI, or from a long-lived agent
workspace that wants to `cat` the file instead of re-running the job).

When a job also reports progress with Hangfire.Console (`WriteProgressBar`) and the host references that package, the result carries a `Progress` list before `Transcript`: one entry per bar with its `Name`, final `Value` (a percentage) and `Updates` count. It is still reported when the run fails or times out. Hangfire.Console keeps no current/total counts or intermediate values, and plain `WriteLine` text is not added to `Transcript`, which stays `ILogger` output. See [docs/hangfire.md](../docs/hangfire.md).

Two important limitations to know before relying on this for debugging:

- **Timeout/cancellation is cooperative only.** `options.Timeout` (default
  five minutes) and Ctrl+C both cancel the `CancellationToken` passed to the
  job's `ExecuteAsync`; a job that ignores the token (no `await` yielding
  back to the runtime, no `cancellationToken.ThrowIfCancellationRequested()`)
  keeps running past the deadline. The harness cannot forcibly abort a
  runaway job's thread.
- **The job is activated directly, not resolved from a running app's DI
  container.** Constructor dependencies are resolved from the
  `IServiceProvider` you pass to `RegisterWorkflowTests` when registered
  there, and anything else (including `ILogger<T>`) is activated via
  `ActivatorUtilities`, so a job with unregistered dependencies (e.g. a real
  `DbContext` or an external API client) needs those registered in that
  service provider, or the job's constructor will fail to activate.

## Running the Hangfire sample

```powershell
dotnet run --project samples\DotNetAgentSurface.Samples.Hangfire
```

The process is self-contained: it creates an in-memory Hangfire storage
(`Hangfire.InMemory`, no Redis/SQL Server backend needed), registers two
recurring jobs (`nightly-cleanup`, `hourly-report`) directly with
`IRecurringJobManager`, then catalogs two **stable** agent operations with
`AddHangfireRecurringOperations`: `list-recurring-hangfire` and
`trigger-recurring-hangfire`. Unlike a per-job catalog, these two operations
never change as recurring jobs are added, removed, or renamed — both query
Hangfire's recurring-job storage at invocation time rather than at catalog
construction time. Running it prints:

- the two stable catalog entries (not one per recurring job);
- the current recurring jobs as returned by `list-recurring-hangfire`;
- confirmation that invoking `trigger-recurring-hangfire` in its default mode
  **enqueues** the job rather than running it — `IRecurringJobManager.Trigger`
  (or `TriggerJob` when the manager supports it) only schedules work for a
  `BackgroundJobServer` to pick up later, and this sample deliberately does
  not start one for that path, so the job body does not execute inline;
- the enqueued jobs as reported back by Hangfire's `IMonitoringApi`, proving
  the operation really reached Hangfire's storage;
- a rejected trigger for an unknown job id, without ever calling into
  Hangfire; and
- an isolated-execution trigger (`HangfireExecutionModel.ExecuteUsingIsolatedInMemoryServer`),
  an explicit opt-in for short-lived CLI/local scenarios: it spins up a
  separate in-memory Hangfire storage/server, runs the job to completion (or
  failure/timeout), and reports the outcome — all without touching the
  application's configured storage.

This mirrors the satellite's real contract: the agent operation means "ask
Hangfire to run this job now", not "run this job's code directly" — except
where the isolated execution model is explicitly opted into, in which case it
means "run this job to completion on a disposable server".

The same run also prints two class-based discovery demos that catalog
job classes directly, rather than jobs already registered with
`IRecurringJobManager`:

- predicate-based discovery via `AddHangfireJobTypes`, which scans an
  assembly for classes matching a caller-supplied predicate; and
- attributed base-class discovery via `RegisterJobs<TJobBase>()` and
  `RegisterJobs<TJobBase, TOptions>()`, which catalog every concrete class
  derived from `HangfireJob` or `HangfireJobWithOptions<TOptions>` in an
  assembly as a stable, kebab-case-named operation — including
  options-binding jobs whose JSON input is bound to `TOptions` before the
  job is enqueued via `IBackgroundJobClient`.

### Using SQL Server storage

The sample uses `Hangfire.InMemory` so it runs without infrastructure. A SQL
Server consumer should keep the same `DotNetAgentSurface.Hangfire` registration
and replace only the storage package/configuration:

```powershell
dotnet add package Hangfire.SqlServer
dotnet add package DotNetAgentSurface.Hangfire
```

```csharp
var connectionString = configuration.GetConnectionString("Hangfire")
    ?? throw new InvalidOperationException("Configure the Hangfire connection string.");
var storage = new SqlServerStorage(connectionString);
var jobManager = new RecurringJobManager(storage);
var catalog = new OperationCatalogBuilder()
    .AddHangfireRecurringOperations(storage, jobManager)
    .Build();
```

Read the connection string from normal application configuration, environment
variables, or a secret store. Do not commit it to source control.

## Legacy .NET Framework sample

`DotNetAgentSurface.Samples.LegacyDesktop` targets `net472` and hosts a
different, minimal `GreeterService` (rather than reusing `TaskTrackerService`,
which targets `net10.0` and would not compile for `net472`). It exercises the
same `OperationCatalog` discovery and `OperationCommandLineAdapter` execution
path as the other CLI sample, but against the `netstandard2.0` build of
`DotNetAgentSurface.Core`/`DotNetAgentSurface.CommandLine` — the same binaries
a WinForms, WPF, or console .NET Framework 4.6.1+ application would reference.

```powershell
dotnet run --project samples\DotNetAgentSurface.Samples.LegacyDesktop -- --help
dotnet run --project samples\DotNetAgentSurface.Samples.LegacyDesktop -- greetings greet --name "Ada" --honorific "Dr."
dotnet run --project samples\DotNetAgentSurface.Samples.LegacyDesktop -- greetings count-letters --name "banana" --letter a
```

On Windows with the .NET Framework installed, `dotnet run` builds and launches
`net472` executables directly. The build also produces a standalone
`legacy-desktop-cli.exe` under `.a\bin\DotNetAgentSurface.Samples.LegacyDesktop\debug\` (the repository's artifacts output) that can be run without the
`dotnet` host, or launched from a WinForms/WPF `net472`/`net48` host
application the same way.
