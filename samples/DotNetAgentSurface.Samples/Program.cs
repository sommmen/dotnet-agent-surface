using DotNetAgentSurface.Samples;
using DotNetAgentSurface.Samples.Commands;
using DotNetAgentSurface.Samples.Commands.HangfireCliDemo;
using DotNetAgentSurface.Samples.Commands.HangfireWalkthrough;

var commands = new Dictionary<string, Command>(StringComparer.OrdinalIgnoreCase)
{
    ["cli"] = new(
        "Task tracker as a one-shot CLI, including skill generation.",
        "cli [<category> <operation> [--name <value>] | generate --output <dir> | check --output <dir>]",
        CliCommand.RunAsync,
        "Runs one operation per process, so task state does not carry over. `cli` alone lists the categories."),
    ["mcp"] = new(
        "Task tracker as an MCP server over stdio.",
        "mcp",
        McpCommand.RunAsync,
        "Long-running: serves JSON-RPC on stdin and stdout until the client disconnects. Needs an MCP client."),
    ["cli-and-mcp"] = new(
        "One composition serving both the MCP server and the CLI, with a global option and a host verb.",
        "cli-and-mcp [mcp | cli <operation> ... | version | cli skill generate|check --out-dir <dir>]",
        CliAndMcpCommand.RunAsync,
        "Without a verb it is long-running: it serves MCP over stdio. `cli ...` and `version` run once and exit."),
    ["run-async"] = new(
        "A CLI over an app it never starts for help: RunAsync with a shared lazy app, guard, flag, credential and a SignalR client hub.",
        "run-async [--token <token> | --auto-login] [<operation> ... | routes | generate --out-dir <dir>]",
        RunAsyncCommand.RunAsync,
        "Runs one operation per process. The app (a loopback web host with an authenticated hub) is built only when an operation runs: `--help`, `generate` and `check` never build it, and `routes` builds it without opening a listener."),
    ["hangfire"] = new(
        "Walkthrough of the four Hangfire discovery satellites over in-memory storage.",
        "hangfire",
        HangfireCommand.RunAsync,
        "Prints a walkthrough and exits; no external Hangfire backend is needed."),
    ["hangfire-cli"] = new(
        "Offline Hangfire CLI composition: recurring jobs, a confirmation policy and workflow tests.",
        "hangfire-cli [Hangfire <operation> ... | Hangfire workflow tests <job> ... | generate --output <dir> | check --output <dir>]",
        HangfireCliCommand.RunAsync,
        "Runs one operation per process over fresh in-memory storage. `hangfire-cli` alone lists the categories."),
    ["aspnetcore"] = new(
        "The catalog over HTTP plus ApiExplorer discovery of the app's own minimal API routes.",
        "aspnetcore [--urls <url> | <category> <operation> ...]",
        AspNetCoreCommand.RunAsync,
        "Long-running when started without an operation (or with --urls): it hosts the web API until stopped. With an operation it runs that operation once through the CLI and exits."),
    ["cap"] = new(
        "Publish CAP messages and run CAP consumers in-process, over in-memory storage and transport.",
        "cap [<category> <operation> ... | list-cap-consumers | generate --output <dir>]",
        CapCommand.RunAsync,
        "Runs one operation per process; no broker is needed. `cap` alone lists the categories."),
    ["cap-rabbitmq-probe"] = new(
        "Probe a RabbitMQ broker with a real AMQP connection, the way the CAP publisher runtime does before it publishes.",
        "cap-rabbitmq-probe [--uri <amqp-uri>]",
        CapRabbitMqProbeCommand.RunAsync,
        "Defaults to amqp://guest:guest@127.0.0.1:5672/. Without a broker it prints why publishing would be skipped; it never prints the user, password or URI."),
    ["signalr"] = new(
        "The four send-signalr-* operations over HTTP, with a SignalR hub.",
        "signalr [--urls <url>]",
        SignalRCommand.RunAsync,
        "Long-running: hosts the web API and the /notifications hub until stopped."),
};

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    PrintCommands(Console.Out);
    return 0;
}

if (!commands.TryGetValue(args[0], out var command))
{
    Console.Error.WriteLine($"Unknown command '{args[0]}'.");
    PrintCommands(Console.Error);
    return 2;
}

var options = args[1..];
if (options is ["--help" or "-h"])
{
    Console.WriteLine($"Usage: das-samples {command.Usage}");
    Console.WriteLine(command.Summary);
    Console.WriteLine(command.Details);
    return 0;
}

try
{
    return await command.Run(options);
}
catch (UsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine($"Usage: das-samples {command.Usage}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{args[0]} failed: {ex.Message}");
    return 1;
}

void PrintCommands(TextWriter writer)
{
    writer.WriteLine("Usage: das-samples <command> [options]   (<command> --help for details)");
    writer.WriteLine();
    foreach (var (name, entry) in commands)
    {
        writer.WriteLine($"  {name,-14} {entry.Summary}");
    }
}


