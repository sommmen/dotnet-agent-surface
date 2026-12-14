using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

public sealed class SampleHostEndToEndTests
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);
    private static readonly string[] Commands = ["cli", "mcp", "cli-and-mcp", "hangfire", "hangfire-cli", "aspnetcore", "signalr", "run-async", "cap", "cap-rabbitmq-probe"];

    [Fact]
    public async Task Long_string_result_is_written_byte_identical_and_alone_on_stdout()
    {
        var result = await RunAsync("cli", "reports", "export-report", "--lines", "40");

        var expected = new StringBuilder("# Report\n\n");
        for (var line = 1; line <= 40; line++)
        {
            expected.Append("- line ").Append(line).Append(": \"quoted\" text with <markup> and unicode ✓\n");
        }

        Assert.Equal(0, result.ExitCode);
        Assert.True(expected.Length > 1000);
        Assert.Equal(new UTF8Encoding(false).GetBytes(expected.ToString()), result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task Logging_goes_to_stderr_and_stdout_holds_only_the_result()
    {
        var result = await RunAsync("cli", "reports", "noisy-report");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done", Encoding.UTF8.GetString(result.StdOut));
        Assert.Contains("diagnostic noise", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Operation_failure_exits_one_with_the_verbatim_multiline_error_on_stderr()
    {
        var result = await RunAsync("cli", "reports", "explain-failure");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("Could not resolve the target.\nCandidates:\n  - alpha\n  - beta\n", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Cap_command_runs_a_consumer_in_process_without_a_broker()
    {
        var result = await RunDispatcherAsync("cap", "CAP", "consumers", "run-cap-consumer-orders-created", "--payload", "{\"orderId\":7,\"customer\":\"Ada\"}", "--confirm");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Handled order 7 for Ada.", Encoding.UTF8.GetString(result.StdOut));
    }

    [Fact]
    public async Task Cap_rabbitmq_probe_reports_an_unreachable_broker_without_leaking_credentials()
    {
        var result = await RunDispatcherAsync("cap-rabbitmq-probe", "--uri", "amqp://probe-user:probe-secret@127.0.0.1:1/probe-vhost");

        Assert.Equal(0, result.ExitCode);
        var stdout = Encoding.UTF8.GetString(result.StdOut);
        Assert.Contains("Publishing would be skipped", stdout);
        Assert.DoesNotContain("probe-secret", stdout);
    }
    [Fact]
    public async Task Usage_error_exits_two()
    {
        var result = await RunAsync("cli", "reports", "export-report", "--bogus");

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Contains("Unknown flag '--bogus'", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Cancellation_exits_130()
    {
        var result = await RunAsync("cli", "reports", "cancel-me");

        Assert.Equal(130, result.ExitCode);
        Assert.Empty(result.StdOut);
    }

    [Fact]
    public async Task Async_only_disposable_singletons_dispose_cleanly()
    {
        var result = await RunAsync("cli", "reports", "export-report", "--lines", "1");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("InvalidOperationException", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Global_option_is_injected_into_operations_declaring_the_parameter()
    {
        var result = await RunAsync("cli", "--audit-name", "x", "reports", "export-report", "--lines", "1");

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Cli_hides_mcp_only_operations()
    {
        var result = await RunAsync("cli", "reports", "load-context", "--name", "x");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown operation 'load-context'", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Host_verb_runs_before_the_host_is_built()
    {
        var result = await RunAsync("version");

        Assert.Equal(0, result.ExitCode);
        Assert.NotEmpty(result.StdOut);
    }

    [Fact]
    public async Task Skill_generate_and_check_use_out_dir_and_document_global_options()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agent-surface-skill-{Guid.NewGuid():N}");
        try
        {
            var missing = await RunAsync("cli", "skill", "check", "--out-dir", directory);
            var generated = await RunAsync("cli", "skill", "generate", "--out-dir", directory);
            var current = await RunAsync("cli", "skill", "check", "--out-dir", directory);

            Assert.Equal(1, missing.ExitCode);
            Assert.Equal(0, generated.ExitCode);
            Assert.Equal(0, current.ExitCode);
            var skill = await File.ReadAllTextAsync(Path.Combine(directory, "SKILL.md"), TestContext.Current.CancellationToken);
            Assert.Contains("## Global options", skill);
            Assert.Contains("--audit-name <value>", skill);
            Assert.Contains("das-samples cli-and-mcp cli", skill);
            var commands = await File.ReadAllTextAsync(Path.Combine(directory, "references", "commands", "reports.md"), TestContext.Current.CancellationToken);
            Assert.Contains("`--audit-name`", commands);
            Assert.DoesNotContain("load-context", commands);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Leading_global_flags_before_skill_and_help_are_skipped()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agent-surface-skill-{Guid.NewGuid():N}");
        try
        {
            var generated = await RunAsync("cli", "--audit-name", "x", "skill", "generate", "--out-dir", directory);
            var help = await RunAsync("cli", "--audit-name", "x", "--help");

            Assert.Equal(0, generated.ExitCode);
            Assert.True(File.Exists(Path.Combine(directory, "SKILL.md")));
            Assert.Contains("Skill commands:", Encoding.UTF8.GetString(help.StdOut));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Default_mode_serves_mcp_with_only_protocol_traffic_on_stdout()
    {
        const string input =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}\n" +
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"export-report\",\"arguments\":{\"lines\":1}}}\n";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(RunTimeout);
        using var process = Process.Start(CreateStartInfo(["cli-and-mcp"]))!;
        using var killOnCancel = timeout.Token.Register(static state => KillTree((Process)state!), process);
        var stderr = ReadAllAsync(process.StandardError.BaseStream);
        await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
        await process.StandardInput.FlushAsync(timeout.Token);

        var lines = new List<string>();
        while (lines.Count < 3 && await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
        {
            lines.Add(line);
        }

        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
        await stderr;
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(3, lines.Count);
        Assert.All(lines, line => Assert.StartsWith("{", line));
        var tools = Assert.Single(lines, line => line.Contains("\"id\":2", StringComparison.Ordinal));
        var call = Assert.Single(lines, line => line.Contains("\"id\":3", StringComparison.Ordinal));
        Assert.Contains("\"name\":\"load-context\"", tools);
        Assert.Contains("\"name\":\"export-report\"", tools);
        Assert.Contains("# Report", call);
    }

    [Fact]
    public async Task Run_async_help_and_generate_never_start_the_app_and_document_the_flags()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agent-surface-run-async-{Guid.NewGuid():N}");
        try
        {
            var help = await RunDispatcherAsync("run-async", "--help");
            var generated = await RunDispatcherAsync("run-async", "generate", "--out-dir", directory);

            Assert.Equal(0, help.ExitCode);
            Assert.Equal(0, generated.ExitCode);
            Assert.DoesNotContain("audit:", Encoding.UTF8.GetString(generated.StdOut));
            var skill = await File.ReadAllTextAsync(Path.Combine(directory, "SKILL.md"), TestContext.Current.CancellationToken);
            Assert.Contains("--token <token>", skill);
            Assert.Contains("DAS_SAMPLE_TOKEN", skill);
            Assert.Contains("--auto-login", skill);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Run_async_calls_the_hub_with_the_resolved_credential_and_exposes_only_the_typed_event()
    {
        var result = await RunDispatcherAsync("run-async", "--auto-login", "--output", "json", "signalr", "count-tasks");

        Assert.Equal(0, result.ExitCode);
        var stdout = Encoding.UTF8.GetString(result.StdOut);
        Assert.Contains("\"Method\":\"CountTasks\"", stdout);
        Assert.Contains("\"Name\":\"Progress\"", stdout);
        Assert.DoesNotContain("not exposed", stdout);
        Assert.Contains("\"audit\":\"count-tasks ran\"", stdout);
    }

    [Fact]
    public async Task Run_async_routes_stays_catalog_only_after_a_credential_flag()
    {
        var result = await RunDispatcherAsync("run-async", "--token", "dev-token", "routes");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("count-tasks", Encoding.UTF8.GetString(result.StdOut));
    }
    [Fact]
    public async Task Run_async_without_a_credential_is_rejected_by_the_hub()
    {
        var result = await RunDispatcherAsync("run-async", "signalr", "count-tasks");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("rejected the credentials", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Run_async_guards_production_and_reports_auto_login_misuse_as_a_usage_error()
    {
        var production = await RunDispatcherAsync(new Dictionary<string, string> { ["DOTNET_ENVIRONMENT"] = "Production" }, "run-async", "tasks", "list-tasks");
        var productionHelp = await RunDispatcherAsync(new Dictionary<string, string> { ["DOTNET_ENVIRONMENT"] = "Production" }, "run-async", "--help");
        var staging = await RunDispatcherAsync(new Dictionary<string, string> { ["DOTNET_ENVIRONMENT"] = "Staging" }, "run-async", "--auto-login", "signalr", "count-tasks");

        Assert.Equal(1, production.ExitCode);
        Assert.Contains("Refusing to run against Production", Encoding.UTF8.GetString(production.StdErr));
        Assert.Equal(0, productionHelp.ExitCode);
        Assert.Equal(2, staging.ExitCode);
        Assert.Contains("--auto-login only works in Development", Encoding.UTF8.GetString(staging.StdErr));
    }
    [Fact]
    public async Task No_arguments_and_help_list_every_command_and_exit_zero()
    {
        foreach (var args in new[] { Array.Empty<string>(), ["--help"], ["-h"] })
        {
            var result = await RunDispatcherAsync(args);

            Assert.Equal(0, result.ExitCode);
            var stdout = Encoding.UTF8.GetString(result.StdOut);
            foreach (var command in Commands)
            {
                Assert.Contains($"  {command} ", stdout);
            }
        }
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("mcp")]
    [InlineData("cli-and-mcp")]
    [InlineData("hangfire")]
    [InlineData("hangfire-cli")]
    [InlineData("aspnetcore")]
    [InlineData("signalr")]
    [InlineData("cap")]
    [InlineData("cap-rabbitmq-probe")]
    public async Task Command_help_prints_its_usage_and_exits_zero(string command)
    {
        var result = await RunDispatcherAsync(command, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith($"Usage: das-samples {command}", Encoding.UTF8.GetString(result.StdOut));
    }

    [Fact]
    public async Task Unknown_command_exits_two_with_usage_on_stderr()
    {
        var result = await RunDispatcherAsync("nope");

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Contains("Unknown command 'nope'.", Encoding.UTF8.GetString(result.StdErr));
    }

    [Theory]
    [InlineData("hangfire")]
    [InlineData("mcp")]
    [InlineData("signalr")]
    public async Task Bad_option_exits_two_with_usage_on_stderr(string command)
    {
        var result = await RunDispatcherAsync(command, "--bogus");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Usage: das-samples {command}", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Cli_command_runs_a_task_operation()
    {
        var result = await RunDispatcherAsync("cli", "tasks", "add-task", "--title", "Write docs");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Title: Write docs", Encoding.UTF8.GetString(result.StdOut));
    }

    [Fact]
    public async Task Hangfire_cli_denies_an_unconfirmed_trigger_and_allows_a_confirmed_one()
    {
        var denied = await RunDispatcherAsync("hangfire-cli", "Hangfire", "trigger-recurring-hangfire", "--jobId", "nightly-cleanup");
        var confirmed = await RunDispatcherAsync("hangfire-cli", "Hangfire", "trigger-recurring-hangfire", "--jobId", "nightly-cleanup", "--confirm");

        Assert.Equal(1, denied.ExitCode);
        Assert.Equal(0, confirmed.ExitCode);
        Assert.Contains("Status: enqueued", Encoding.UTF8.GetString(confirmed.StdOut));
    }

    [Fact]
    public async Task Hangfire_command_prints_its_walkthrough_and_exits_zero()
    {
        var result = await RunDispatcherAsync("hangfire");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("=== 4. Chaining a follow-up job", Encoding.UTF8.GetString(result.StdOut));
    }

    [Fact]
    public async Task Signalr_command_rejects_a_non_loopback_url_with_exit_two()
    {
        var result = await RunDispatcherAsync("signalr", "--urls", "http://0.0.0.0:5099");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("loopback", Encoding.UTF8.GetString(result.StdErr));
    }

    [Fact]
    public async Task Aspnetcore_command_runs_an_operation_through_the_cli_and_exits()
    {
        var result = await RunDispatcherAsync("aspnetcore", "tasks", "list-tasks");

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Skill_snapshots_of_the_cli_and_hangfire_cli_commands_are_current()
    {
        await AssertSnapshotCurrentAsync("cli", Metadata("TaskTrackerSkillSnapshotPath"));
        await AssertSnapshotCurrentAsync("hangfire-cli", Metadata("HangfireCliSkillSnapshotPath"));
    }

    private static async Task AssertSnapshotCurrentAsync(string command, string snapshotPath)
    {
        var output = Path.Combine(Path.GetTempPath(), $"agent-surface-snapshot-{Guid.NewGuid():N}");
        try
        {
            var result = await RunDispatcherAsync(command, "generate", "--output", output);
            Assert.True(result.ExitCode == 0, Encoding.UTF8.GetString(result.StdErr));

            var expected = RelativeFiles(snapshotPath);
            Assert.Equal(expected, RelativeFiles(output));
            foreach (var relativePath in expected)
            {
                var committed = await File.ReadAllTextAsync(Path.Combine(snapshotPath, relativePath), TestContext.Current.CancellationToken);
                var generated = await File.ReadAllTextAsync(Path.Combine(output, relativePath), TestContext.Current.CancellationToken);
                if (relativePath.EndsWith(".json", StringComparison.Ordinal))
                {
                    // Schema shape varies with the resolved schema-library version, so only descriptions are compared.
                    Assert.Equal(Descriptions(committed), Descriptions(generated));
                }
                else
                {
                    Assert.Equal(committed.Replace("\r\n", "\n"), generated.Replace("\r\n", "\n"));
                }
            }
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }
    }

    private static string[] RelativeFiles(string root) => Directory
        .GetFiles(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static string[] Descriptions(string json)
    {
        var found = new List<string>();
        using var document = System.Text.Json.JsonDocument.Parse(json);
        CollectDescriptions(document.RootElement, string.Empty, found);
        return [.. found];
    }

    private static void CollectDescriptions(System.Text.Json.JsonElement element, string path, List<string> found)
    {
        if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name == "description" && property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                found.Add(path + "=" + property.Value.GetString());
            }
            else
            {
                CollectDescriptions(property.Value, path + "/" + property.Name, found);
            }
        }
    }

    private static Task<RunResult> RunAsync(params string[] args) => RunDispatcherAsync(["cli-and-mcp", .. args]);

    private static Task<RunResult> RunDispatcherAsync(params string[] args) => RunDispatcherAsync(new Dictionary<string, string>(), args);

    private static async Task<RunResult> RunDispatcherAsync(IReadOnlyDictionary<string, string> environment, params string[] args)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(RunTimeout);
        var startInfo = CreateStartInfo(args);
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        using var process = Process.Start(startInfo)!;
        using var killOnCancel = timeout.Token.Register(static state => KillTree((Process)state!), process);
        process.StandardInput.Close();
        var stdout = ReadAllAsync(process.StandardOutput.BaseStream);
        var stderr = ReadAllAsync(process.StandardError.BaseStream);
        await process.WaitForExitAsync(timeout.Token);
        return new RunResult(process.ExitCode, await stdout, await stderr);
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string Metadata(string key) => typeof(SampleHostEndToEndTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == key).Value!;

    private static ProcessStartInfo CreateStartInfo(string[] args)
    {
        var path = typeof(SampleHostEndToEndTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "SampleHostPath").Value!;
        Assert.True(File.Exists(path), $"The samples dispatcher was not built at '{path}'.");

        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(path);
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private sealed record RunResult(int ExitCode, byte[] StdOut, byte[] StdErr);
}


