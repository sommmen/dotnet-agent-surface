# Command-line and MCP usage details

Back to the [README](../README.md).

The category is the command group and the operation name is the leaf command. Nested categories extend the chain from left to right (for example, `projects archived list`), while an operation without a category stays at the root (`myapp-cli find-customer ...`). Category and operation lookup is case-insensitive, but help output is sorted using ordinal rules so the result is deterministic. Two operations that normalize to the same full command path are rejected during catalog construction; the CLI reports the collision as a structured error rather than selecting one based on discovery order.

One executable can serve both surfaces. `DotNetAgentSurface.Hosting` provides
`AgentSurfaceApplication`: `myserver` runs the MCP stdio server and `myserver cli <operation> ...` runs the
CLI over the same `Microsoft.Extensions.Hosting` composition. See
[docs/development/cli-adapter.md](development/cli-adapter.md#dual-surface-hosting) and
`samples/DotNetAgentSurface.Samples` (`cli-and-mcp`). A `string` result is printed verbatim; flags accept
`--name=value`, bare booleans, `--no-name`, kebab-case names, `@file` and `-` (stdin) values.

CLI operation output defaults to token-efficient TOON. Use `--output json` for compact JSON (or `--output toon` explicitly). For object lists, `--fields name,id` selects output fields. By default list items are trimmed to 4 scalar columns at every depth, ranked so identifying fields come first (`id`, `key`, `code`, `name`, `title`, `number`, `status`, `state`, `type`, `email`, then names ending in `Name`, `Number`, `Code`, `Status` or `Title`, then other scalars, and last foreign keys ending in `Id` and `*Url`/`*Uri`), taken from the union of properties across the items; when columns were dropped the result carries a `columns` note. Long strings are truncated. `--full` keeps every column of every list item (including nested objects and lists) and does not truncate strings. Plain `--fields` names apply to the primary list: the top-level list, otherwise the first (shallowest) list of objects in the result (an empty list counts only in a list-response shape: a paging sibling such as `totalCount`, 
or a list named `items`, `data`, `results`, `records`, `value` or `rows`; other empty and primitive lists are 
ignored). A dotted name such as `items.id,items.name` addresses a nested list by a suffix of its property path (`items` matches `Body.items`, as does `Body.items`), and several lists can be addressed in one flag. Selected lists keep only the requested fields, in order, while sibling values such as `totalCount` stay. When an object result has no list of objects, plain names select properties of its main object (a `Body`, `Json`, `data` or `result` property holding an object, such as the ASP.NET Core `Body`), falling back to the result itself for a name that only matches a root property (`--fields StatusCode`); siblings such as `StatusCode` and `ContentType` stay, and an unknown name lists the main object's fields. A dotted name such as `Body.id,Body.code` selects properties of the object at that path. `--fields` is repeatable and also accepts space-separated values, so an unquoted PowerShell list (`--fields items.id items.number`, which PowerShell passes as separate arguments, or one space-joined token) works: after the operation name, `--fields` also takes the following tokens that look like field names (letters, digits, `_`, `.` and commas only) once every positional parameter of the operation is filled; before the operation name, and while a positional is still unfilled, the next token is left alone (`get --fields id order/1` still reads `order/1` as the path). An unknown field or collection path exits 2. `--headers` (default off) asks operations that wrap an HTTP call, such as ASP.NET Core API operations, to include the HTTP response headers in their result; it is ignored by operations that do not, and it never turns a text result into an error. `--fields` and `--full` apply to object results only; with an operation that returns a string they exit 2 instead of being ignored. The requested format is available to operations as `IOperationContext.OutputFormat`, and `AgentSurfaceApplication.BindOutputFormat(configKey)` maps it to a host configuration key so string-returning hosts can render JSON. Missing required parameters exit 2 (`missing required --name`). An operation registered with `PositionalParameters` also takes those inputs as bare arguments in order (`get order/1` equals `get --path order/1`); `--` ends flag parsing so a value that starts with `-` can be passed (`get -- -weird`), too many positionals or a parameter supplied both ways exits 2, and the usage line is `get <path> [--query <string[]>]`. An operation that throws `OperationUsageException` reports a usage error: exit 2 with the message shown verbatim (a plain `OperationException` exits 1). Also, `ConfigureSession(o => o.SensitiveKeys.Add("key"))` masks a session value in `cli session show`. Library diagnostics written to `Console.Out` during an `AgentSurfaceApplication` CLI command go to stderr, so stdout carries only the result and stays machine-readable.

### Side-effect blocks

An `IOperationInvocationFilter` can attach named side-effect reports to a result through `OperationInvocationResult.SideEffects` (for example `DotNetAgentSurface.Cap` adds an `events` entry listing the messages an operation published). `AgentSurfaceApplication` passes every DI-registered `IOperationInvocationFilter` to its default `OperationInvoker`. The CLI prints each entry on stdout as a root property of the rendered output, after `--fields` projection so a field selection never drops it, and never truncated. A result that is not an object (a list, a scalar or `null`), or one that already has a property of the same name, is wrapped as `{ result: <value>, events: ... }`; a list keeps its usual `count`/`items` shape inside `result`. A string result is written verbatim, followed by a blank line and the side-effect block rendered in the requested format. When the operation fails, the error stays on stderr with its usual exit code and the side-effect block is written to stdout. An adapter constructed without a renderer and run without `--output`, `--fields` or `--full` (the legacy raw-JSON mode) prints the bare result and omits side effects, so its output stays byte-for-byte unchanged.

It is also exposed as an MCP tool named `find-customer` and an entry in generated skill documentation. The category-chain behavior is the current routing decision; the fluent registration, diagnostics, projection, and output-rendering work needed to complete it are tracked in [docs/development/testing-and-open-decisions.md](development/testing-and-open-decisions.md#planned-work-items).

## Hosting a CLI over your own service provider

An application that owns its composition root can call `AgentSurfaceCliHost.RunAsync(args, catalog, () => app.Services)` from `DotNetAgentSurface.Hosting` instead of wiring an adapter by hand. The factory is invoked lazily and at most once; the options set the skill name, description, executable name, output directory, renderer, extra policies and whether the created provider is disposed (`DisposeServices`, default `true`; set it to `false` when the caller owns the provider).

### Adopting `RunAsync` without starting the application

A tool that turns an existing application into an agent CLI usually needs more than a lazy provider. The second `RunAsync` overload takes factories that receive an `AgentSurfaceCliContext` (`Args` with the consumer flags removed, `IsCatalogOnly`, `Environment`, `Flags`) and is configured through opt-in options, so help, `generate`, `check` and `skill` still never build the application graph:

```csharp
var accessor = new CliCredentialAccessor();           // hand it to a SignalR hub's AccessTokenProvider
return await AgentSurfaceCliHost.RunAsync(args,
    context => BuildCatalog(context.IsCatalogOnly),   // cheap tooling graph for catalog-only commands
    context => BuildApp().Services,                   // lazy, once, only when an operation runs
    options =>
    {
        options.ExecutableName = "mytool";
        options.Environment = new AgentSurfaceCliEnvironmentGuard
        {
            RefusedEnvironments = { "Production" },
            OverrideEnvironmentVariable = "MYTOOL_ALLOW_PRODUCTION",
        };
        options.Flags.Add(new("--auto-login", "Development only: sign in as the seeded user"));
        options.OnFlagsParsed = context => { if (context.Flags.Has("--auto-login")) Environment.SetEnvironmentVariable("AUTOLOGIN", "true"); };
        options.Credential = new()
        {
            Flag = "--token", ValueName = "jwt", EnvironmentVariable = "MYTOOL_TOKEN", Description = "Bearer token",
            Accessor = accessor,
            Resolver = async (context, cancellationToken) => await MintDevTokenAsync(context.Services, cancellationToken),
        };
        options.CatalogOnlyCommands.Add("routes");
        options.ResolveFiltersFromServices = true;
    });
```

- **Per-operation services**: the context passed to the services factory also carries the selected `Operation` and its `Category`. The services factory runs only after an operation is selected, so a host with two graphs can route there, for example `context => context.Category == "jobs" ? jobsHost.Services : webHost.Services`. Both are `null` in the catalog factory and `OnFlagsParsed`.
- **Environment guard** (`Environment`): reads `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, then `DefaultEnvironment` (`Production`). An environment that equals or starts with a refused name exits 1 with one line before the catalog or services are built, unless the override variable is `true`. Catalog-only commands are not guarded unless `GuardCatalogOnlyCommands` is set. `PinEnvironment` (default on) writes the resolved name to both variables.
- **Consumer flags** (`Flags`): removed from the arguments before commands are parsed, listed in the generated skill's global options, and readable through `Flags.Has`/`Flags.Get` in `OnFlagsParsed`, the factories and the credential resolver. `OnFlagsParsed` runs before the catalog is built, so it can set configuration the application reads while building.
- **Credential** (`Credential`): the flag beats the environment variable, which beats the optional `Resolver`. The resolver runs only when an operation is about to run, never for help or usage errors. The result flows into `OperationInvocationContext.Credential` and the `CliCredentialAccessor` before the operation runs, and the flag, environment variable and description are listed in the generated skill. The host never forges an identity: whatever the credential authenticates is decided by the service that receives it.
- **Filters** (`ResolveFiltersFromServices`): every `IOperationInvocationFilter` registered in the application is resolved from the lazy provider when an operation runs, so a filter such as the CAP publisher's side-effect reporter works without building the host for help or `generate`.
- **Catalog-only detection**: `AgentSurfaceCliHost.IsCatalogOnly(args, extraCommands, globalOptions)` is true for no arguments, `--help`/`-h`, `generate`, `check`, `skill generate|check` and the declared extra commands, so a consumer can choose a cheap composition before `RunAsync`.
- **Configuration errors**: an `AgentSurfaceConfigurationException` (an `ArgumentException`) thrown by a factory, `OnFlagsParsed`, the credential resolver or an operation exits 2 with its message on one line. `AddSignalRClientHub` throws it for a bad hub name, URL or an empty hub; the overload that takes a `Func<IServiceProvider, Uri>` defers the URL check until the operation runs.

#### Sharing one lazily built application between the catalog and the services

A catalog that needs the application (for example to list ASP.NET Core API Explorer routes) and the services factory must see the same instance. `RunAsync` never builds anything itself, so share one `Lazy<T>` between the two factories:

```csharp
var app = new Lazy<WebApplication>(() => BuildApp());
return await AgentSurfaceCliHost.RunAsync(args,
    context => BuildCatalog(context.IsCatalogOnly ? null : app.Value),   // catalog-only commands never touch `app`
    _ => app.Value.Services,                                              // the very same instance
    options => { options.CatalogOnlyCommands.Add("routes"); /* ... */ });
```

Help, `generate`, `check` and `skill` build neither the application nor run the credential resolver, which runs only just before an operation executes (after the services factory has produced the provider it receives). Commands that need the catalog but no secrets can build a cheap tooling application through `context.IsCatalogOnly`. A `Lazy<T>` built inside the catalog factory is the same one the services factory returns, so the application is built once per process. `SkillName`, `SkillDescription`, `ExecutableName` and `SkillGlobalOptions` all flow into `generate`; the credential flag, its environment variable and the consumer flags are listed there automatically, and `SkillGlobalOptions` adds more.
#### One process for many calls

Each CLI run pays the application's startup cost. `AgentSurfaceCliHost.ServeAsync` is the opt-in resident mode: the catalog is built once, the service provider is built lazily on the first call, and every call then runs in its own dependency-injection scope with the same invoker, safety policies, confirmation, filters and credential chain as `RunAsync`. The consumer owns the verb: `serve` is not reserved by `RunAsync`, and one-shot behaviour is unchanged. Only one stdio host can own a process.

**Why a snapshot.** On Windows a process that runs `dotnet out\app.dll` keeps `app.dll` and its dependencies open, so `dotnet build` of that application fails with `MSB3027`/`MSB3021` while the process lives. A resident session must therefore run from a copy. `AgentSurfaceCliHost.PrepareServeSnapshotAsync(sourceEntryAssemblyPath, snapshotDirectory)` copies the framework-dependent build output (the whole folder of the entry assembly, including `.deps.json`, `.runtimeconfig.json`, satellites and native libraries) into a new or empty directory and returns the staged entry assembly. Run it as a short-lived verb that exits, then start the client on the staged copy:

```text
dotnet out\mytool.dll prepare-serve C:\Users\me\.mytool\snapshots\1
dotnet C:\Users\me\.mytool\snapshots\1\mytool.dll serve --protocol jsonl
dotnet C:\Users\me\.mytool\snapshots\1\mytool.dll serve --protocol mcp
```

The client starts the staged `dotnet <staged>\mytool.dll serve ...` command itself, so it owns exactly the process that serves and exits. A `serve` started from the original build output is refused with exit code 2 and a message that asks for a prepared snapshot. `ServeAsync` and `PrepareServeSnapshotAsync` are wired by the consumer's `Main`:

```csharp
if (args is ["prepare-serve", var directory])
{
    Console.WriteLine(await AgentSurfaceCliHost.PrepareServeSnapshotAsync(typeof(Program).Assembly.Location, directory));
    return 0;
}

if (args is ["serve", ..])
{
    var protocol = args.Contains("mcp") ? AgentSurfaceCliServeProtocol.McpStdio : AgentSurfaceCliServeProtocol.JsonLines;
    var index = Array.IndexOf(args, "--idle-timeout-seconds");
    var idle = TimeSpan.FromSeconds(index < 0 ? 300 : int.Parse(args[index + 1]));
    return await AgentSurfaceCliHost.ServeAsync([], catalog, BuildServices, Configure,
        new AgentSurfaceCliServeOptions { Protocol = protocol, IdleTimeout = idle });
}

return await AgentSurfaceCliHost.RunAsync(args, catalog, BuildServices, Configure);
```

`BuildServices` must return a provider that supports scopes (a `ServiceProvider` from `IServiceCollection` does) and must serve every operation of the catalog: the context it receives has no `Operation`. Register per-call state as scoped.

**JSON lines.** One UTF-8 JSON object per line on stdin, one response line on stdout, no prompt or banner. A line over 1 MiB is answered with a usage error and skipped. Requests:

```json
{"operation":"tasks add-task","inputs":{"title":"Write docs"},"confirm":false,"yes":false,"full":false,"credential":"<token>"}
{"command":"exit"}
```

`operation` is the command path (`tasks add-task`) or a bare name or alias that is unique in the catalog. `inputs` are passed to the operation unchanged as JSON, so `null`, arrays and literal `-` keep their meaning; unknown or missing inputs are usage errors. Only `operation` is required. Responses:

```json
{"exitCode":0,"output":"added: Write docs"}
{"exitCode":0,"output":"...","sideEffects":{"audit":"..."}}
{"exitCode":1,"code":"operation_failed","error":"title is blocked"}
{"exitCode":2,"code":"usage","error":"Unknown input 'surprise' for 'ping'. Inputs: none."}
{"exitCode":1,"code":"stale_build","error":"Build output changed. Prepare a new snapshot and restart this serve session."}
{"exitCode":0,"output":"bye"}
```

`output` is the rendered result as one escaped string (TOON by default, the configured renderer otherwise, `full` lifts the projection limits), and non-empty side effects come beside it. A malformed line gets one usage-error response and serving continues. The per-call `exitCode` is 0 on success, 1 for an operation failure, 2 for a usage error and 130 for a cancelled call. The process exit code is 0 on `exit`, end of input or idle timeout, 2 for a launch or configuration error (including a start from the original build output), 1 when the environment guard refuses or on a fatal error, and 130 on external cancellation.

**MCP.** `--protocol mcp` serves the catalog's MCP tools over stdio as newline-delimited JSON-RPC, using the same tool names, aliases and results as the application MCP host. There is no exit tool: close stdin. Progress and elicitation are not part of this API; request cancellation is.

**Safety and credentials, as in the one-shot CLI.** The environment guard, `OnFlagsParsed`, the safety policies, custom policies and filters run for every call, and the guard refuses with the same message before anything is built. A dangerous operation is refused until the request carries `"confirm":true` and `"yes":true` (`yes` alone is not approval; MCP uses `_meta["io.dotnetagentsurface/confirmation"]` with `{"confirmed":true}` or `{"dangerousConfirmed":true}`). The credential is per call: the `credential` request field, or `_meta["io.dotnetagentsurface/credential"]` in MCP, beats the environment variable, which beats the resolver. The credential flag itself (`--token`) is rejected at startup, the value is never an operation input and is never logged or echoed, and the `CliCredentialAccessor` is cleared before the next call can start. Calls run one at a time, so a concurrent MCP client cannot see another call's credential. Services must read the credential during the call and must not cache it in singletons.

**Stdout stays protocol only.** While serving, `Console.Out` is redirected process-wide to stderr, so logs, factory output and writes from background threads cannot corrupt the protocol. Do not capture or open the raw stdout yourself, and write nothing to it before `ServeAsync` starts. Diagnostics, including the idle stop message, go to stderr.

**Rebuilds, staleness and restart.** The snapshot records the length and last write time of every file in the original output. Before each call the host compares them with the output; a changed, added or removed file (or an unreadable output) makes the session stale for good, and every later call is answered with `stale_build` (an MCP tool error with the same message) without running anything. A call that was already running finishes. To pick up the rebuild, stop the process, prepare a new snapshot and start it again; delete a snapshot directory yourself after its process has exited. Detection is stat-based: a rebuild that leaves every length and timestamp unchanged is not detected, and there is no hot reload.

**Idle timeout.** `IdleTimeout` (default five minutes, `--idle-timeout-seconds` in the snippet) stops the process with exit code 0 when no request arrives for that long, with stdin still open. The countdown is suspended while a call runs, so a call longer than the timeout is never cut short, and restarts when the last response is sent.

**Deployment restrictions.** The guarantee covers framework-dependent local output. Do not open, watch, load plugins from or write logs into the original output folder from the served process, do not point probing or additional-deps paths at it, and do not use symbolic links or junctions inside the output (preparation rejects them). Use a restricted directory you own for snapshots; they hold a copy of everything the build shipped.

**Connection reuse for SignalR hubs.** By default `AddSignalRClientHub` opens one `HubConnection` per call and closes it afterwards, in serve mode too. Set `hub.Options.ReuseConnectionInSession = true` to let a resident serve process (JSON lines or MCP) keep one connection per registered hub for the whole session, so connection-scoped hub methods work: a group subscribe and a later unsubscribe reach the hub as the same `Context.ConnectionId`. The one-shot command line and every host without a session ignore the option. The semantics are fixed:

- **Reconnect.** The library never uses SignalR's automatic reconnect. A call that finds the connection no longer connected, or fails because the connection broke or timed out, discards it, and the next call opens a fresh one (a new `ConnectionId`, so group membership is gone). A hub method that throws a `HubException` keeps the connection.
- **URL or credential change.** The connection is keyed by the resolved hub URL and, when a credential is in play, by a hash of it. A call with a different URL or credential closes the old connection and opens a new one.
- **Credentials.** A call that carries a per-call credential (the `credential` request field, the environment variable or the resolver) gets a connection of its own that closes when the call ends, so no credential outlives its call. Set `hub.Options.KeepCredentialedConnection = true` to opt in to keeping it; that connection stays authenticated for the session and is reused only by calls with the same credential. Only the hash is stored, and shared connections use WebSockets or server-sent events, never long polling, which would ask the token provider again after the call.
- **Caller events.** Handlers registered with `CaptureCallerEvent` are added for the call and removed afterwards, so an event is captured only by the call that asked for it, and anything arriving between calls is dropped.
- **Dispose.** Every connection is closed when the session ends: an `exit` request, end of input, the idle timeout, cancellation or a fatal error. The idle timeout counts requests, not connections, so a silent hub-side subscription does not keep the process alive.

**Not part of this mode.** Delivery of server messages between calls (a subscription that outlives one call) is not offered: nothing is buffered while no call runs. Automatic re-snapshot or reload after a rebuild is likewise not offered.