# .NET Agent Surface

Expose a .NET application's existing capabilities to people and AI agents as an MCP server, a CLI and generated skill files, from one annotated catalog.

You annotate an operation once with `[AgentOperation]`. MCP tools, CLI commands, JSON schemas and `SKILL.md` files are all generated from the same `OperationCatalog`, so they cannot drift apart. The alternative is to hand-write each surface (an MCP SDK tool, a `System.CommandLine` command and a skill document) and keep their names, parameters, validation and safety rules in sync yourself.

**Status:** preview, pre-1.0. The public API is implemented and tested but may change between preview releases; breaking changes are listed in [CHANGELOG.md](CHANGELOG.md).

```text
Existing application services
          |
 [AgentOperation] methods
          |
     OperationCatalog
      /      |       \
    MCP     CLI    SKILL.md
```

## Quickstart

Create a console app and add the hosting package (preview packages need `--prerelease`):

```powershell
dotnet new console -n Hello
cd Hello
dotnet add package DotNetAgentSurface.Hosting --prerelease
```

Replace `Program.cs` with one annotated operation and a host:

```csharp
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hosting;
using Microsoft.Extensions.DependencyInjection;

return await AgentSurfaceApplication.RunAsync(args, app =>
{
    app.ExecutableName = "hello";
    app.ConfigureServices(builder => builder.Services.AddSingleton<GreetingOperations>());
    app.ConfigureMcp(mcp => mcp.WithStdioServerTransport().WithAgentSurfaceCatalog());
    app.ConfigureCatalog(_ => OperationCatalog.Discover(typeof(GreetingOperations)));
});

public class GreetingOperations
{
    [AgentOperation("greet", "Greets a person by name", Category = "greetings")]
    public string Greet(string name) => $"Hello, {name}!";
}
```

Run the operation from the command line:

```powershell
dotnet run -- cli greetings greet --name Ada
```

```text
Hello, Ada!
```

`dotnet run -- cli --help` lists the catalog, and `dotnet run` with no arguments starts the same catalog as an MCP stdio server.

## Usage

The category is the command group and the operation name is the leaf command, so `[AgentOperation("find-customer", "Find a customer by email address", Category = "customers")]` becomes:

```text
myapp-cli customers find-customer --email customer@example.com
```

It is also exposed as the MCP tool `find-customer` and as an entry in the generated skill documentation. Nested categories extend the chain (`projects archived list`); an operation without a category stays at the root. See [CLI output, flags and hosting](docs/cli-usage.md) for output formats (TOON by default, `--output json`), flag syntax and exit codes.

To keep a committed skill directory current, a host that references `DotNetAgentSurface.CommandLine` can opt in to an after-build check with `-p:AgentSurfaceSkillCheck=true` (or regeneration with `-p:AgentSurfaceSkillGenerate=true`); nothing runs by default. A stale skill fails that build, which also blocks `dotnet run -- generate`; the [troubleshooting note](docs/development/skill-generation.md#troubleshooting-a-stale-skill-blocks-generate) lists the escape hatches (`-p:AgentSurfaceSkillCheck=false`, `-p:AgentSurfaceSkillGenerate=true`) and the `AgentSurfaceSkillCheckSeverity=warning` option. See [skill generation](docs/development/skill-generation.md#generator-command-diagnostics-and-msbuild-integration).

A consuming application can build separate host processes and generated documentation from one shared automation assembly:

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

## Packages

| Package | Purpose |
| --- | --- |
| `DotNetAgentSurface.Core` | Catalog, invocation pipeline, schema generation |
| `DotNetAgentSurface.CommandLine` | CLI adapter and skill generator |
| `DotNetAgentSurface.Mcp` | MCP adapter over stdio |
| `DotNetAgentSurface.Hosting` | One executable serving MCP and CLI through `AgentSurfaceApplication` |
| `DotNetAgentSurface.AspNetCore` | Discovers operations from ASP.NET Core [API Explorer](docs/aspnetcore.md), or serves any route through generic [get/post/outes commands](docs/aspnetcore.md#generic-http-commands) |
| `DotNetAgentSurface.Hangfire` | Exposes [Hangfire](docs/hangfire.md) recurring and class-based jobs |
| `DotNetAgentSurface.SignalR` | Server-to-client SignalR send operations and opt-in client-to-server hub calls |
| `DotNetAgentSurface.Cap.RabbitMq` | Optional [AMQP-level broker probe](docs/cap.md#publisher-runtime) (handshake, credentials, virtual host) for the CAP publisher runtime |
| `DotNetAgentSurface.Cap` | Publishes [DotNetCore.CAP](docs/cap.md) events, reports their real send outcome from a CLI host, and runs CAP consumers directly |

Descriptions can come from XML comments instead of repeating them in the attribute; see [Descriptions from XML comments](docs/xml-descriptions.md).

## Requirements

- Building this repository needs the .NET SDK pinned in [global.json](global.json).
- `Core`, `CommandLine` and `Mcp` multi-target `net10.0;netstandard2.0`, which covers .NET Framework 4.6.1+; the `LegacyDesktop` sample (a separate project, because it cannot join the `net10.0` dispatcher) validates that path on a real `net472` host. The other packages target `net10.0`.
- Built on the [MCP C# SDK](https://www.nuget.org/packages/ModelContextProtocol/), [System.CommandLine](https://www.nuget.org/packages/System.CommandLine) and [NJsonSchema](https://www.nuget.org/packages/NJsonSchema/).

## Design principles

- **Explicit exposure:** only annotated methods enter the catalog.
- **One source of truth:** MCP, CLI, schemas, and skill files derive from the same metadata.
- **Shared policy enforcement:** authentication, authorization, validation, and confirmation belong in the common invocation layer.
- **Safe protocol hosting:** MCP stdout is reserved for protocol messages; diagnostics go to stderr.
- **Agent-friendly contracts:** operations prefer simple DTOs and JSON-compatible values.
- **Token-efficient CLI output:** generated CLIs follow [AXI](https://github.com/kunchenguid/axi/blob/main/.agents/skills/axi/SKILL.md) conventions, including compact [TOON](https://toonformat.dev/) output, minimal default projections, explicit truncation, and actionable next-step guidance, with a stable JSON mode for interoperability.
- **Visible risk:** destructive operations are marked and require an appropriate confirmation policy.
- **Deterministic generation:** identical catalog input produces identical documentation and schemas.

## Limitations

- Pre-1.0: pin an exact preview version; packages may break between versions.
- Protected ASP.NET Core endpoints are cataloged but denied on invocation until a trusted invocation-context contract exists; see [open issues](https://github.com/sommmen/dotnet-agent-surface/issues).
- Parameterized Minimal API operations require API Explorer descriptions and are not available until ASP.NET Core has populated them.
- XML-comment descriptions need the declaring assembly's `.xml` file next to the DLL; single-file publish, trimming and Native AOT can lose them (see [Descriptions from XML comments](docs/xml-descriptions.md)).

## Where next

- [Samples](samples/README.md): one runnable dispatcher with a command per surface, plus the `net472` sample, with commands.
- [CLI output, flags and hosting](docs/cli-usage.md), [ASP.NET Core API Explorer](docs/aspnetcore.md), [Hangfire](docs/hangfire.md), [CAP](docs/cap.md), [XML descriptions](docs/xml-descriptions.md).
- [Testing prerelease packages](docs/prerelease-packages.md) and the [local package workflow](docs/local-packages.md).
- [DEVELOPMENT.md](DEVELOPMENT.md): architecture, build, test and design documents in [docs/development](docs/development).
- [Open issues](https://github.com/sommmen/dotnet-agent-surface/issues) and [CHANGELOG.md](CHANGELOG.md).

## License

Source under the Apache License 2.0 ([LICENSE](LICENSE)); official binaries (the NuGet packages) under the Open Source Maintenance Fee EULA ([OSMFEULA.txt](OSMFEULA.txt)).
