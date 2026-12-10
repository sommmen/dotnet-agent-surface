# CLI adapter

Design notes for `DotNetAgentSurface.CommandLine`, which turns catalog
descriptors into a generated CLI. See the
[development hub](../../DEVELOPMENT.md) for how this fits with the rest of
the project, and [core catalog and abstractions](core-catalog.md) for the
shared model it consumes.

## CLI adapter

The CLI adapter will use System.CommandLine to generate commands and options from the same descriptors. It should provide:

- predictable category and command naming;
- required options and defaults equivalent to MCP binding;
- discoverable `--help` output;
- machine-readable TOON output by default plus an explicit JSON mode;
- meaningful exit codes;
- non-interactive confirmation flags for destructive operations;
- cancellation propagation where practical.

Hosts that authenticate a caller out of band can pass an
`OperationInvocationContext` to `OperationCommandLineAdapter` or to an individual
`ExecuteAsync` call. The context is never read from operation arguments.

Human-friendly formatting can be layered on later, but automation must have a stable output mode from the start.

## Argument and output conventions

Operation inputs are flags after the operation name:

- `--name value`, `--name=value`, bare boolean switches (`--include-all-builds`)
  and `--no-<name>`.
- Parameter names accept kebab-case aliases (`--context-name` for `contextName`),
  and operation names treat `_` and `-` alike (`run-query` invokes `run_query`).
  Help and generated skills show the kebab-case form.
- Text is parsed as JSON only when the parameter type needs it. `string`, `char`,
  `Guid`, enum, date and time parameters receive the text verbatim, so `123`,
  `null` and `true` bind to a `string` parameter.
- `@path` reads the value from a file (`@@` escapes a literal leading `@`) and `-`
  reads standard input, for long queries.
- Array parameters take repeated flags (`--include A --include B`) or one JSON array.
- Parameters listed in `OperationRegistrationOptions.PositionalParameters` (or `AgentOperationAttribute.PositionalParameters`)
  also accept bare arguments, filled in the listed order: `get order/1` equals `get --path order/1`. Positional
  tokens go through the same `@file` / `-` handling and type conversion as flags and may be mixed with flags. Only the last
  positional may be an array; it takes every remaining token. A literal `--` ends flag parsing, so `get -- -weird` passes
  `-weird` as a value. Too many positionals, or a parameter given both ways, exits 2. Operations without positional
  parameters still reject a bare argument. Help renders `get <path> [--query <string[]>]`, and the skill references list
  `` `<path>` / `--path` ``. MCP stays on named arguments.

Required parameters are enforced: a parameter without a default value (exactly the `required`
list of the MCP input schema, `OperationParameterDescriptor.IsRequired`, so a nullable parameter
without a default is still required) must be supplied, otherwise the command exits 2 with
`missing required --context-name`. Help prints friendly type names (`string`, `integer`, `boolean`,
`string[] (repeatable)`, `object (JSON: skip, take)` with the property names, enum values as
`Alpha|Beta`). An unknown operation exits 2 and prints the operation names only, with up to three
did-you-mean suggestions.

A `string` result is written verbatim: never JSON-quoted, projected or truncated.
`--output` and `--format` also reach the operation: the requested `json` or `toon` is available as
`IOperationContext.OutputFormat` (`null` when the flag is absent), so an operation that renders its
own text can honour it. `--fields` and `--full` shape object results only (`--full` keeps every
list column and untruncated strings at every depth; `--fields` takes plain names for the primary
list or dotted paths such as `items.id` for nested lists or `Body.id` for objects, see [CLI usage](../cli-usage.md); the flag is repeatable and takes space-separated values only in operation-argument position once positionals are filled, never before the operation name); combined with an operation
that returns a string they exit 2 with `--fields is not supported for this operation's text output`
instead of being silently ignored. Operation errors keep
their newlines unless `OperationCommandLineOptions.FlattenOperationErrors` is set;
usage errors stay single-line. `OperationCommandLineOptions.ResultRenderer` receives
the raw object result. Exit codes: 0 success, 1 operation failure, 2 usage error,
130 cancellation. An operation throws `OperationUsageException` (an `OperationException`) to report bad caller
input as a usage error: the invoker sets `OperationInvocationResult.IsUsageError`, the message stays verbatim and the CLI exits 2.

Adapter flags (`--output`, alias `--format`, `--fields`, `--full`, `--headers`, `--confirm`,
`--yes`) and host-declared global options are global before the operation name.
`--headers` is a boolean switch like `--full`, but it only sets `OperationInvocationContext.IncludeResponseHeaders`
for operations that wrap an HTTP exchange; it is not an explicit output format, so a host `ResultRenderer`
still applies, and text results ignore it.
After the operation name they are global only when the operation does not declare a
parameter with the same name, so an operation can own `--output`.

`OperationCatalog.ForSurface(AgentSurface.Cli)` filters by
`AgentOperationAttribute.Surfaces` (`All`, `Mcp`, `Cli`); the adapter and the skill
generator hide operations that are not exposed on the CLI.

## Dual-surface hosting

`DotNetAgentSurface.Hosting` runs one executable as an MCP server and a CLI over
`Microsoft.Extensions.Hosting`:

```csharp
return await AgentSurfaceApplication.RunAsync(args, app =>
{
    app.ConfigureServices(builder => builder.Services.AddSingleton<MyService>());
    app.ConfigureMcp(mcp => mcp.WithStdioServerTransport().WithAgentSurfaceCatalog());
    app.ConfigureCatalog(services => OperationCatalog.Discover(typeof(MyService)));
    app.AddGlobalOption("--connection", injectAs: "connectionName");
    app.AddGlobalOption("--assembly", configKey: "TargetAssemblyPath");
    app.AddVerb("hooks", HooksCommand.RunAsync);
});
```

- **Mode selection:** a registered verb runs its handler before any host is built;
  `CliVerb` (default `cli`) runs the CLI; `McpVerb` (default `mcp`) runs the server;
  otherwise `DefaultSurface` (default `Mcp`) applies. In MCP mode configuration-style
  arguments (`--Key=Value`, `--Key value`, `/Key=Value`, `Key=Value`) still reach the host
  builder; anything else (an unknown verb such as `verison`, or a flag such as `--foo`) prints
  the usage to stderr and exits 2 instead of starting the server. No arguments still starts it.
- **Version:** a lone `--version` or `-v` runs the registered `version` verb when the host has
  one; otherwise it prints the entry assembly's informational version (build metadata after `+`
  dropped) and exits 0, on either default surface. The root `--help` lists it.
- **CLI mode:** the host is built from configuration only, never from operation
  arguments. Hosted services are not started unless they implement
  `ICliHostedService`. Logging goes to standard error at `Warning`. Ctrl+C cancels
  the operation (exit 130). Output goes to stdout, errors to stderr, and the host is
  disposed with `DisposeAsync`, so async-only disposable singletons are safe.
- **Global options:** `injectAs` fills the named parameter only on operations that
  declare it; `configKey` becomes a configuration value before the host is built.
- **Output format:** `app.BindOutputFormat("Render:Format", format => format)` maps the
  `--output`/`--format` value (`json` or `toon`) to that configuration key before the host is built, so
  a host whose operations return pre-rendered strings can render in the requested format. The optional
  map translates the value; nothing is set when the flag is absent or is a host verb's own `--output`
  (`skill`, `session`). `OperationCommandLineAdapter.ReadOutputFormat` is the underlying helper.
- **Skills:** `cli skill generate --out-dir <dir>` and `cli skill check` render the
  skill with a Global options section and the `<exe> cli` command prefix.
- `ConfigureCatalog` receives the built service provider, so a `targetFactory` can
  resolve from DI.

### Session state

Stateful flows such as `load_assembly` → `list_contexts` → `run_query` need state that
outlives one operation call. MCP servers are long-lived, but every CLI invocation is a new
process, so the host provides an `IAgentSession` (`Id`, `Get<T>`, `Set<T>`, `Remove`, `GetOrAdd<T>`, `Update<T>`) that
works the same on both surfaces. Operations take it as an injected service (a constructor
parameter); it is never an operation parameter and never appears in a schema.

```csharp
public sealed class TargetOperations(IAgentSession session, TargetRegistry registry)
{
    [AgentOperation("load_assembly")]
    public string Load(string path) { registry.Load(path); session.Set("target", path); return path; }
}

// Rebuild live state from the persisted intent before each CLI invocation.
public sealed class TargetInitializer(TargetRegistry registry) : IAgentSessionInitializer
{
    public ValueTask InitializeAsync(IAgentSession session, CancellationToken ct)
    {
        if (session.Get<string>("target") is { } path) registry.Load(path);
        return ValueTask.CompletedTask;
    }
}
```

- **MCP:** an in-memory session (process lifetime for stdio). It never touches disk.
- **CLI:** a JSON file at `%LOCALAPPDATA%\<app>\sessions\<id>.json` on Windows or
  `$XDG_STATE_HOME/<app>/sessions/<id>.json` (default `~/.local/state`) elsewhere, readable
  by the current user only (an ACL on Windows, mode 0600 on Unix). It is loaded before the
  invocation and saved only after a successful one. `Save` takes a short exclusive lock on
  `<id>.json.lock`, re-reads the file, applies only the keys this invocation `Set` or
  `Remove`d, and replaces the file atomically (temp file plus rename), so parallel CLI runs
  that touch different keys keep each other's changes. The file records `updatedAt`.
- **Concurrent writes to one key:** `Set` is still last-writer-wins per key. For create-once
  values (a signing key) use `GetOrAdd<T>(key, factory)`, and for read-modify-write of one
  value (adding to a dictionary) use `Update<T>(key, current => ...)`. In the file session both
  run under the lock against freshly read state and **persist immediately** (not on `Save`);
  the delegate runs while the lock is held, so keep it quick. In-memory sessions run them
  atomically in process. They are default interface members (`net10.0`); on `netstandard2.0`
  they are `AgentSessionExtensions` extension methods (atomic for `InMemoryAgentSession` and
  `FileAgentSession`, a non-atomic fallback for foreign implementations).
- **Session id**, in order: `--session <id>`, the `<APP>_SESSION` environment variable, then
  a hash of the current directory (`cwd-<hash>`), which gives per-workspace state by default.
  Ids are 1-128 letters, digits, `.`, `_` or `-`.
- **Initializers:** every registered `IAgentSessionInitializer` runs after the host is built
  and before the operation is invoked (not for help, `skill` or `session` commands). A
  throwing initializer is logged as a warning and does not block the command.
- **Commands:** `cli session show` prints the id, the file path and the stored values;
  `cli session clear` deletes the file. `cli session` and `cli skill` without a subcommand exit 2
  with the usage text on stderr (`--help` still exits 0). An operation named `session` takes precedence. Global
  flags (`--session`, `--output`/`--format`, `--fields`, `--full`, `--headers`, `--confirm`, `--yes` and every
  `AddGlobalOption`) are accepted before or after `session show|clear` and
  `skill generate|check` (`OperationCommandLineAdapter.RemoveGlobalFlags`); `skill` keeps its own
  `--output` as an alias of `--out-dir`. An unknown trailing flag still exits 2 with the usage
  text, and `session --help` / `skill --help` list the honoured global flags.
- **Configuration:** `app.ConfigureSession(o => ...)` sets `AppName` (state directory and
  env var; defaults to the entry assembly name), `StateDirectory`, `TimeToLive` (default 30
  days; expired files are pruned when a session opens, `null` disables) and
  `WorkingDirectory`.
- **Sensitive keys:** `app.ConfigureSession(o => o.SensitiveKeys.Add("cursorKey"))` makes `session show`
  print `***` instead of the value (keys match case-insensitively). Masking only keeps the value out of
  terminal output and logs; the file still holds it.

**Never store secrets in a session.** The file is plain JSON. Keep connection strings,
tokens and passwords in configuration or user secrets, and store only names and paths. Use
`SensitiveKeys` for values such as a signing key that must persist but should not be displayed.
## Discovering commands

The root invocation (`<executable> --help`, or no arguments) lists uncategorized
operations and top-level categories. When categories are present, the generated
help also states the drill-down form:

```text
<executable> <category> [<sub-category> ...] --help
```

Run that command at each level to list its operations and nested categories, then
invoke a displayed operation path with its flags. For example,
`tasktracker-cli projects --help` explores the `projects` category and
`tasktracker-cli projects archived --help` explores a nested `archived` category.

`SkillGeneratorCommand` deliberately remains independent of
`OperationCommandLineAdapter`, so a host that opts into the `generate` and
`check` skill-reference verbs must advertise and dispatch them itself. The sample
CLI hosts use this pattern:

```csharp
var result = SkillGeneratorCommand.CanHandle(args)
    ? await SkillGeneratorCommand.ExecuteAsync(
        args,
        catalog,
        outputDirectoryDefault: "skill",
        generationOptions: skillOptions)
    : await adapter.ExecuteAsync(args);
```

When using that optional command surface, make its two verbs visible in the
host's own root help or usage banner (for example,
`generate [--out-dir <directory>]` and `check [--out-dir <directory>]`). Keeping
this host-level avoids claiming those verbs exist for hosts that don't wire
`SkillGeneratorCommand`.

## AXI and token efficiency

Generated CLIs should support the [Agent eXperience Interface (AXI)](https://github.com/kunchenguid/axi/blob/main/.agents/skills/axi/SKILL.md) conventions. This is an output-boundary concern: operation inputs, schemas, and normalized results remain JSON-compatible internally, while the CLI can render compact [TOON](https://toonformat.dev/) by default for agent-oriented use and retain an explicit JSON mode for interoperability and scripting.

The CLI adapter and operation metadata should make it possible to:

- emit minimal list projections by default and expose `--fields` for additional fields;
- truncate large values with their total size and an actionable `--full` escape hatch;
- include cheap aggregate counts or derived status when these prevent a likely follow-up call;
- represent successful empty results explicitly rather than emitting ambiguous blank output;
- return structured, actionable errors and meaningful exit codes without leaking dependency details;
- treat already-satisfied mutations as successful no-ops where the operation declares idempotent semantics;
- reject unknown commands, arguments, and options before invocation;
- complete every operation non-interactively through arguments and options;
- keep stdout structured and route progress and diagnostics to stderr;
- provide a compact no-argument discovery view with common commands and next steps.

AXI presentation policy must not be inferred solely from arbitrary DTO shapes. `OperationDescriptor` will need optional output metadata for summary fields, expandable or truncatable fields, aggregate information, and idempotency. Safe defaults should still work when implementers provide none.

Ambient session hooks described by AXI may be offered later as an explicit, idempotent installation feature. They are complementary to generated skills: hooks provide compact live context at a per-session token cost, while skills load on demand and carry no cost in unrelated sessions. Hook installation must never occur as a side effect of normal commands.

See also: the [`cli` command of the samples dispatcher and the `legacy-desktop-cli` sample](../../samples/README.md), which exercise `OperationCommandLineAdapter`.
