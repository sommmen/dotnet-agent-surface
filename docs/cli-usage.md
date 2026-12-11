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

Each CLI run pays the application's startup cost. A long-running companion is the next step and is not part of `RunAsync`: host the same catalog with `DotNetAgentSurface.Mcp` over stdio (`myserver` already does this through `AgentSurfaceApplication`), or add a small `serve` verb that reads one JSON line per call (`{"operation":"...","inputs":{...}}`) and writes one result line, reusing the lazy provider and the same invoker, policies and filters. Credentials would still be per call, resolved by the same flag, environment and resolver chain, so a stale token never outlives its call.

Two constraints shape that mode, and the work is tracked in [#177](https://github.com/sommmen/dotnet-agent-surface/issues/177):

- **It must never lock the application's build output.** A resident process that runs from the application's own build output holds the application's and the tool's DLLs open, so `dotnet build` of that application fails with file-lock errors while an agent session is open. A long-running mode that blocks building defeats the inner loop it is meant to speed up.
- **Connection-scoped hub methods need it.** `AddSignalRClientHub` opens one `HubConnection` per call and closes it afterwards, so a method whose meaning depends on the connection (group subscribe and unsubscribe, cancel by request id, a subscription that outlives one call) cannot work in a one-shot CLI. Only a process that keeps the connection open between calls can offer them.

