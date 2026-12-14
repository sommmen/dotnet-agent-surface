# Samples

Runnable samples that expose one task-tracker service, a Hangfire composition and
an ASP.NET Core API through the MCP, CLI and skill surfaces of
DotNetAgentSurface, without duplicating any operation definitions.

## Prerequisites

- The .NET SDK pinned in [`global.json`](../global.json). The `LegacyDesktop`
  sample targets `net472` and runs on Windows only.
- No credentials or external services: every sample uses in-memory state
  (SQL Server for Hangfire is an optional edit described below). The one command that talks to a broker,
  `cap-rabbitmq-probe`, works without one and reports the refused connection.

## Quick start

From the repository root:

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples -- cli tasks add-task --title "Write docs"
```

```text
Id: 1
Title: Write docs
Notes: null
IsCompleted: false
```

Run the dispatcher without arguments to list its commands, or `<command> --help`
for one command's usage. Exit codes are 0 (ok), 2 (usage error: unknown command or
bad option, with the usage on stderr) and 1 (the use case failed).

## Samples

`DotNetAgentSurface.Samples` is one dispatcher app with one sub-command per use
case; every command is `dotnet run --project samples/DotNetAgentSurface.Samples -- <command>`
from the repository root. State is in memory, so it does not carry over between
processes. A command marked long-running keeps running until you stop it.

| Sample | Command | Shows | Needs |
| --- | --- | --- | --- |
| `DotNetAgentSurface.Samples` | `cli tasks list-tasks` | Operation catalog executed by `AgentSurfaceCliHost` | nothing |
| `DotNetAgentSurface.Samples` | `cli tasks add-task --title "Write docs"` | A required and an optional parameter | nothing |
| `DotNetAgentSurface.Samples` | `cli generate --output samples/DotNetAgentSurface.Samples/skills/cli` | Writing `SKILL.md`, `commands.md` and `schemas.json` | nothing |
| `DotNetAgentSurface.Samples` | `cli check --output samples/DotNetAgentSurface.Samples/skills/cli` | Drift check of the checked-in skill, for CI | nothing |
| `DotNetAgentSurface.Samples` | `mcp` | The catalog as an MCP server on the SDK host builder (long-running, stdio JSON-RPC) | an MCP client |
| `DotNetAgentSurface.Samples` | `cli-and-mcp` or `cli-and-mcp mcp` | One executable serving the MCP stdio server (long-running) | an MCP client |
| `DotNetAgentSurface.Samples` | `cli-and-mcp cli tasks add-task --title "Write docs"` | The CLI surface of the same composition | nothing |
| `DotNetAgentSurface.Samples` | `cli-and-mcp cli --audit-name nightly reports export-report --lines 3` | A global option injected into an operation, and a `string` result printed verbatim | nothing |
| `DotNetAgentSurface.Samples` | `cli-and-mcp version` | A host-owned verb | nothing |
| `DotNetAgentSurface.Samples` | `cli-and-mcp cli skill generate --out-dir skill` / `cli-and-mcp cli skill check --out-dir skill` | Skill generation and drift check built into the host | nothing |
| `DotNetAgentSurface.Samples` | `run-async --auto-login signalr count-tasks` | `RunAsync(ctx => catalog, ctx => services)` over a shared lazy app: environment guard, consumer flag, credential resolver, DI invocation filter and a SignalR client hub | nothing |
| `DotNetAgentSurface.Samples` | `run-async generate --out-dir skill` | Skill generation that never builds the app and lists the credential and consumer flags | nothing |
| `DotNetAgentSurface.Samples` | `hangfire` | Recurring, ad-hoc and attributed Hangfire job discovery, printed as a walkthrough | nothing |
| `DotNetAgentSurface.Samples` | `hangfire-cli Hangfire list-recurring-hangfire` | Stable recurring-job listing over in-memory storage | nothing |
| `DotNetAgentSurface.Samples` | `hangfire-cli Hangfire trigger-recurring-hangfire --jobId nightly-cleanup` | Fail-closed confirmation: denied, exit 1 | nothing |
| `DotNetAgentSurface.Samples` | `hangfire-cli Hangfire trigger-recurring-hangfire --jobId nightly-cleanup --confirm` | The same trigger once confirmed | nothing |
| `DotNetAgentSurface.Samples` | `hangfire-cli generate --output samples/DotNetAgentSurface.Samples/skills/hangfire-cli` / `hangfire-cli check --output samples/DotNetAgentSurface.Samples/skills/hangfire-cli` | Offline skill snapshot without storage | nothing |
| `DotNetAgentSurface.Samples` | `hangfire-cli Hangfire workflow tests damage-sync-job --workflowOptions '{"tillAgo":"00:15:00"}' --confirm --yes` | Running a job directly and capturing its log transcript | nothing |
| `DotNetAgentSurface.Samples` | `aspnetcore` | The catalog over `GET/POST /operations` plus API Explorer discovery (long-running web host) | an HTTP client |
| `DotNetAgentSurface.Samples` | `aspnetcore tasks list-tasks` | The same catalog executed once through the CLI, without starting the web host | nothing |
| `DotNetAgentSurface.Samples` | `cap CAP consumers run-cap-consumer-orders-created --payload '{"orderId":7,"customer":"Ada"}' --confirm` | Running a `[CapSubscribe]` consumer in-process, without a broker or storage | nothing |
| `DotNetAgentSurface.Samples` | `cap CAP publish-cap-message --name orders.created --payload '{"orderId":7}' --confirm` | `AddCapPublishOperation` with the publisher runtime: the real send outcome and the `events` side-effect block | nothing |
| `DotNetAgentSurface.Samples` | `cap CAP list-cap-consumers` | Listing the consumers CAP knows about | nothing |
| `DotNetAgentSurface.Samples` | `cap-rabbitmq-probe --uri amqp://user:password@host:5672/vhost` | `UseRabbitMqProbe`: an AMQP handshake, credentials and virtual host check that names the broker but never the user or password; without a broker it prints why publishing would be skipped | a RabbitMQ broker for a passing result (optional) |
| `DotNetAgentSurface.Samples` | `signalr` | The four `send-signalr-*` operations through `POST /operations/{name}` (long-running web host) | an HTTP client, a SignalR client |
| `DotNetAgentSurface.Samples.LegacyDesktop` | `dotnet run --project samples/DotNetAgentSurface.Samples.LegacyDesktop -- greetings greet --name "Ada" --honorific "Dr."` | `Core` and `CommandLine` on real .NET Framework (`netstandard2.0` build) | Windows with the `net472` targeting pack |

`DotNetAgentSurface.Samples.TaskTracker` is the shared service library and has no entry point.

`LegacyDesktop` is the one sample that stays its own project. It targets `net472`
on Windows, which a `net10.0` dispatcher cannot host, so it keeps the dispatcher's
exit codes (0 ok, 2 usage error, 1 failure) in a project of its own. Its command
is the whole `dotnet run` line.

## Where next

- The [root README](../README.md) and the [development guide](../DEVELOPMENT.md).
- The [CLI adapter design](../docs/development/cli-adapter.md).

## Projects

- **DotNetAgentSurface.Samples.TaskTracker**: a small in-memory task tracker
  service annotated with `[AgentOperation]`. This is the single source of
  truth for the sample's behavior; it has no knowledge of the CLI or MCP
  adapters.
- **DotNetAgentSurface.Samples** (`das-samples`): the dispatcher. Each
  command lives in `Commands/`:
  - `cli`: discovers the `TaskTrackerService` operation catalog and executes a
    single command per process invocation through `AgentSurfaceCliHost`.
  - `mcp`: exposes the same catalog as an MCP server over stdio through the
    SDK host builder (`AddMcpServer().WithStdioServerTransport().WithOperations(...)`);
    `cli-and-mcp` still shows the zero-DI `McpOperationServer` alternative through the hosting library.
  - `cli-and-mcp`: serves both surfaces through `AgentSurfaceApplication` over
    `Microsoft.Extensions.Hosting` with real dependency injection: no verb runs the
    MCP stdio server, `cli <operation>` runs the CLI. See "Running the combined
    CLI+MCP command" below.
  - `hangfire`: a self-contained walkthrough (`Hangfire.InMemory`, no
    external backend) of the recurring-job, job-type, attributed base-class and
    job-status discovery satellites. Because it deliberately demonstrates all of
    them side by side, its `HangfireCommand.cs` is several hundred lines; the
    `hangfire-cli` composition below is the representative size for a CLI that
    only needs one satellite.
  - `hangfire-cli`: an offline CLI over one Hangfire satellite, with a
    `DamageSyncJob` registered through `RegisterWorkflowTests<TJobBase, TOptions>`
    so an agent can run a job directly and capture its `ILogger` transcript.
  - `aspnetcore`: a minimal API host that exposes the same catalog over HTTP,
    combined with its own routes discovered through the ApiExplorer satellite
    (`DotNetAgentSurface.AspNetCore`).
  - `signalr`: a hosted SignalR sample that maps `NotificationsHub` at
    `/notifications` and exposes the four stable server-to-client send
    operations through HTTP at `/operations/{name}`, with the confirmation policy
    explicit for demonstration purposes.
- **DotNetAgentSurface.Samples.LegacyDesktop** (`legacy-desktop-cli`): a
  separate, self-contained sample that targets `net472` instead of `net10.0`
  to demonstrate `DotNetAgentSurface.Core` and `DotNetAgentSurface.CommandLine`
  running on real .NET Framework, consuming their `netstandard2.0` build. See
  the "Legacy .NET Framework sample" section below.

## Running the SignalR command

Start the hosted command (`--urls <url>` picks the address):

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples -- signalr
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

Each command process starts with an empty, in-memory task list (there is no
persistence layer), so state does not carry over between separate CLI
invocations. Run multiple operations in the same process (e.g. through an
MCP command, which stays alive) to see state changes reflected.

## Generating a CLI skill file

The `cli` command is the complete CLI skill-generation sample.
It derives its command catalog from `TaskTrackerService` and supplies explicit
skill metadata, so the checked-in skill documents the actual
`das-samples cli` command rather than the output-folder name. The generated
files include the concise agent entry point, a detailed operation reference,
and machine-readable parameter schemas:

- [`SKILL.md`](DotNetAgentSurface.Samples/skills/cli/SKILL.md) — instructions,
  command index, and representative invocations for an agent.
- [`commands.md`](DotNetAgentSurface.Samples/skills/cli/references/commands.md)
  — generated operation commentary, parameters, idempotency, safety level,
  and operation examples.
- [`schemas.json`](DotNetAgentSurface.Samples/skills/cli/references/schemas.json)
  — generated JSON schemas for programmatic consumers.

The `hangfire-cli` command has its own checked-in snapshot under
[`skills/hangfire-cli`](DotNetAgentSurface.Samples/skills/hangfire-cli/SKILL.md).

Regenerate these committed artifacts from the repository root after changing
an `[AgentOperation]` declaration:

```powershell
# Write the generated skill files included with this repository.
dotnet run --project samples/DotNetAgentSurface.Samples -- cli generate --output samples/DotNetAgentSurface.Samples/skills/cli
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli generate --output samples/DotNetAgentSurface.Samples/skills/hangfire-cli

# Fail when the checked-in files drift from the operation catalog; suitable for CI.
dotnet run --project samples/DotNetAgentSurface.Samples -- cli check --output samples/DotNetAgentSurface.Samples/skills/cli
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli check --output samples/DotNetAgentSurface.Samples/skills/hangfire-cli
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

## Running the ASP.NET Core command

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples -- aspnetcore
```

Without an operation the command hosts the web API until stopped, and `--urls <url>`
picks the address. With an operation (`aspnetcore tasks list-tasks`) it runs that
operation once through the CLI and exits.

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

## Running the CLI command

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples -- cli --help
dotnet run --project samples/DotNetAgentSurface.Samples -- cli tasks add-task --title "Write docs"
dotnet run --project samples/DotNetAgentSurface.Samples -- cli tasks list-tasks
dotnet run --project samples/DotNetAgentSurface.Samples -- cli tasks complete-task --id 1
dotnet run --project samples/DotNetAgentSurface.Samples -- cli tasks remove-task --id 1
```

`complete-task` and `remove-task` act on task 1 in the same process, and a one-shot
CLI process starts empty, so they exit 1 here; use an MCP command for multi-step flows.

`remove-task` is marked `AgentSafetyLevel.Dangerous` while the other operations
are marked `Safe`; the generated MCP tool annotations (`destructiveHint`,
`readOnlyHint`) reflect this metadata. `cli` runs through `AgentSurfaceCliHost`, which applies `DangerousOperationConfirmationPolicy`,
so `remove-task` needs `--confirm --yes`. See `AdapterPolicyEquivalenceTests` in
`DotNetAgentSurface.Core.Tests.Unit` for how the same policy enforces identical
confirmation/denial behavior across the CLI and MCP adapters.

## Running the run-async command

`run-async` is the full flow of the second `AgentSurfaceCliHost.RunAsync` overload, the one to copy when you turn an application that owns its composition root into an agent CLI. See [Adopting RunAsync without starting the application](../docs/cli-usage.md#adopting-runasync-without-starting-the-application).

```powershell
# Never starts the app: help, skill generation, and the catalog-only 'routes' command.
dotnet run --project samples/DotNetAgentSurface.Samples -- run-async --help
dotnet run --project samples/DotNetAgentSurface.Samples -- run-async generate --out-dir skill
dotnet run --project samples/DotNetAgentSurface.Samples -- run-async routes

# Builds the app on first use (a loopback web host with an authenticated SignalR hub) and calls the hub as a client.
dotnet run --project samples/DotNetAgentSurface.Samples -- run-async --auto-login signalr count-tasks
dotnet run --project samples/DotNetAgentSurface.Samples -- run-async --token dev-token signalr watch-tasks

# Rejected by the hub, exit 1; refused before anything is built, exit 1; a usage error, exit 2.
dotnet run --project samples/DotNetAgentSurface.Samples -- run-async signalr count-tasks
DOTNET_ENVIRONMENT=Production dotnet run --project samples/DotNetAgentSurface.Samples -- run-async tasks list-tasks
DOTNET_ENVIRONMENT=Staging dotnet run --project samples/DotNetAgentSurface.Samples -- run-async --auto-login signalr count-tasks
```

What it demonstrates, in `samples/DotNetAgentSurface.Samples/Commands/RunAsyncCommand.cs`:

- **One shared lazy app.** The catalog (for the hub URL) and the services use the same `Lazy<WebApplication>`, so the app is built once, and not at all for help or `generate`.
- **Environment guard.** `Environment` refuses `Production` unless `DAS_SAMPLE_ALLOW_PRODUCTION=true`, before anything is built; help and `generate` are not guarded.
- **Consumer flag and credential.** `--auto-login` is a consumer flag. `Credential` reads `--token`, then `DAS_SAMPLE_TOKEN`, then a resolver that returns the sample's development token only for `--auto-login` in Development, and the resolved value reaches the SignalR hub through a `CliCredentialAccessor`.
- **Catalog-only commands.** `routes` is a `CatalogOnlyCommands` entry and builds the app in a tooling composition that opens no listener.
- **Filters from DI.** `ResolveFiltersFromServices` runs the application's `IOperationInvocationFilter` (here an `audit` side effect) when an operation runs.
- **SignalR client hub.** `AddSignalRClientHub` resolves the URL when the operation runs, authenticates with the credential and exposes only the typed `Progress` event.

## Running the MCP command

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples -- mcp
```

Long-running: it serves JSON-RPC on stdin and stdout until the client disconnects.

The process communicates over stdio using JSON-RPC (MCP protocol). It does not
write anything other than protocol messages to stdout, so it can be wired
directly into any MCP-compatible client. For example, after sending an
`initialize` request and an `initialized` notification, a `tools/list` request
returns the four operations above with their generated JSON schemas and safety
annotations.

## Running the combined CLI+MCP command

The `cli` and `mcp` commands are separate compositions, which can make it look like
a host has to pick one surface or the other. `cli-and-mcp` uses
`AgentSurfaceApplication` (`DotNetAgentSurface.Hosting`) to serve both from one
executable and one dependency-injection composition: the services, the
operation catalog and the `--audit-name` global option are declared once.

```powershell
# MCP mode (default) - stdio JSON-RPC server
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp mcp

# CLI mode - the "cli" verb
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp cli --help
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp cli tasks add-task --title "Write docs"
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp cli --audit-name nightly reports export-report --lines 3

# Host-owned verb and skill generation
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp version
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp cli skill generate --out-dir skill
dotnet run --project samples/DotNetAgentSurface.Samples -- cli-and-mcp cli skill check --out-dir skill
```

The two modes are never active in the same process: MCP's stdio transport
reserves stdout for JSON-RPC traffic. In CLI mode stdout carries only the
result (a `string` result such as `export-report` is written byte for byte),
errors and logging go to stderr, hosted services are not started, and the exit
code is 0, 1 (operation failure), 2 (usage error) or 130 (cancelled).
`load-context` is declared `Surfaces = AgentSurfaces.Mcp`, so it is listed over
MCP and hidden from the CLI. The `DotNetAgentSurface.Hosting.Tests.Integration` project
runs this command end to end to verify those guarantees. Task state does not
persist across CLI invocations.

## Running the offline Hangfire CLI composition command

```powershell
# List the current in-memory recurring jobs.
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli Hangfire list-recurring-hangfire

# Denied without a prompt; exits 1 and schedules nothing.
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli Hangfire trigger-recurring-hangfire --jobId nightly-cleanup

# Approved by the shared fail-closed confirmation policy.
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli Hangfire trigger-recurring-hangfire --jobId nightly-cleanup --confirm

# Generate and verify a checked-in-or-CI skill snapshot without connecting to external storage.
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli generate --output samples/DotNetAgentSurface.Samples/skills/hangfire-cli
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli check --output samples/DotNetAgentSurface.Samples/skills/hangfire-cli
```

The `hangfire-cli` command is a complete composition example:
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
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli Hangfire workflow tests --help

# Run it directly. Options are bound as a single JSON object matching the job's
# options record — here, WorkflowJobOptions(TimeSpan TillAgo).
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire-cli `
  Hangfire workflow tests damage-sync-job `
  --workflowOptions '{"tillAgo":"00:15:00"}' `
  --confirm --yes
```

The result is a JSON `HangfireWorkflowTestResult` with the job's full log
transcript inline (`Transcript`), how it ended (`Status`: `Succeeded`,
`Failed`, `TimedOut`, or `Cancelled`), elapsed time, and — when
`options.ArtifactDirectory` is configured (see `Commands/HangfireCliCommand.cs`) — a path to the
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

## Running the Hangfire command

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples -- hangfire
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
  `BackgroundJobServer` to pick up later, and this command deliberately does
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
path as the `cli` command, but against the `netstandard2.0` build of
`DotNetAgentSurface.Core`/`DotNetAgentSurface.CommandLine` — the same binaries
a WinForms, WPF, or console .NET Framework 4.6.1+ application would reference.
It is a separate project, not a dispatcher command, because a `net472` host cannot
be folded into the `net10.0` dispatcher. It keeps the dispatcher's exit codes:
0 ok, 2 usage error, 1 failure (an unexpected exception).

```powershell
dotnet run --project samples/DotNetAgentSurface.Samples.LegacyDesktop -- --help
dotnet run --project samples/DotNetAgentSurface.Samples.LegacyDesktop -- greetings greet --name "Ada" --honorific "Dr."
dotnet run --project samples/DotNetAgentSurface.Samples.LegacyDesktop -- greetings count-letters --name "banana" --letter a
```

On Windows with the .NET Framework installed, `dotnet run` builds and launches
`net472` executables directly. The build also produces a standalone
`legacy-desktop-cli.exe` under `.a\bin\DotNetAgentSurface.Samples.LegacyDesktop\debug\` (the repository's artifacts output) that can be run without the
`dotnet` host, or launched from a WinForms/WPF `net472`/`net48` host
application the same way.