using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
public sealed class ServeProcessEndToEndTests(ServeProcessEndToEndTests.Fixture fixture) : IClassFixture<ServeProcessEndToEndTests.Fixture>
{
    [Fact]
    public async Task Reuses_the_app_across_calls()
    {
        await using var server = await fixture.ServerAsync();
        Assert.Equal(2, (await server.JsonAsync("{not json")).GetProperty("exitCode").GetInt32());
        Assert.DoesNotContain("graph-built", server.Error);
        Assert.Equal("v1", Output(await server.JsonAsync("""{"operation":"ping"}""")));
        var first = Output(await server.JsonAsync("""{"operation":"scope-id"}"""));
        var second = Output(await server.JsonAsync("""{"operation":"scope-id"}"""));
        Assert.NotEqual(first, second);
        await server.ExitJsonAsync();
        Assert.Equal(1, server.Error.Split("graph-built").Length - 1);
    }

    [Fact]
    public async Task Rebuilds_live_source_and_refuses_the_next_call()
    {
        var work = fixture.CopyForRebuild();
        var live = Path.Combine(work, "live");
        var build = await fixture.BuildAsync(work, live);
        Assert.True(build.ExitCode == 0, build.Error);
        var entry = Path.Combine(live, "Fixture.dll");
        var before = SHA256.HashData(await File.ReadAllBytesAsync(entry, TestContext.Current.CancellationToken));
        var staged = await fixture.PrepareAsync(entry);
        await using (var server = ProcessSession.Start(staged, "serve", "--protocol", "jsonl"))
        {
            Assert.Equal("v1", Output(await server.JsonAsync("""{"operation":"ping"}""")));
            var source = Path.Combine(work, "Program.cs");
            await File.WriteAllTextAsync(source, (await File.ReadAllTextAsync(source, TestContext.Current.CancellationToken)).Replace("\"v1\"", "\"v2\""), TestContext.Current.CancellationToken);
            build = await fixture.BuildAsync(work, live);
            Assert.True(build.ExitCode == 0, build.Error);
            Assert.DoesNotContain("MSB3027", build.Error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("MSB3021", build.Error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("being used by another process", build.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(server.HasExited);
            var after = SHA256.HashData(await File.ReadAllBytesAsync(entry, TestContext.Current.CancellationToken));
            Assert.False(before.AsSpan().SequenceEqual(after));
            var stale = await server.JsonAsync("""{"operation":"ping"}""");
            Assert.Equal("stale_build", stale.GetProperty("code").GetString());
            Assert.Contains("Prepare a new snapshot and restart", stale.GetProperty("error").GetString());
            await server.ExitJsonAsync();
            Assert.Equal(1, server.Error.Split("ping-executed").Length - 1);
        }
        await using (var fresh = ProcessSession.Start(await fixture.PrepareAsync(entry), "serve", "--protocol", "jsonl"))
        {
            Assert.Equal("v2", Output(await fresh.JsonAsync("""{"operation":"ping"}""")));
            await fresh.ExitJsonAsync();
        }
        await using (var direct = ProcessSession.Start(entry, "serve", "--protocol", "jsonl"))
        {
            Assert.Equal(2, await direct.WaitAsync());
            Assert.Contains("prepared snapshot", direct.Error);
        }
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await using var hold = ProcessSession.Start(entry, "hold");
        Assert.Equal("holding", await hold.ReadLineAsync());
        Assert.Throws<IOException>(() => File.WriteAllBytes(entry, new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public async Task Matches_cli_safety_and_does_not_keep_call_credentials()
    {
        var staged = await fixture.PrepareAsync(fixture.Entry);
        await using (var serve = ProcessSession.StartIn("Production", staged, "serve", "--protocol", "jsonl"))
        await using (var run = ProcessSession.StartIn("Production", staged, "run", "ping"))
        {
            Assert.Equal(1, await serve.WaitAsync());
            Assert.Equal(1, await run.WaitAsync());
            Assert.Equal(run.Error, serve.Error);
            Assert.Contains("Refusing to run against Production", serve.Error);
        }
        await using var server = ProcessSession.Start(staged, "serve", "--protocol", "jsonl");
        Assert.Equal(1, (await server.JsonAsync("""{"operation":"wipe"}""")).GetProperty("exitCode").GetInt32());
        Assert.Equal(0, (await server.JsonAsync("""{"operation":"wipe","confirm":true,"yes":true}""")).GetProperty("exitCode").GetInt32());
        var present = await server.JsonAsync("""{"operation":"credential","credential":"secret-label"}""");
        Assert.Equal("present", Output(present));
        Assert.DoesNotContain("secret-label", present.GetRawText());
        Assert.Equal("absent", Output(await server.JsonAsync("""{"operation":"credential"}""")));
        await server.ExitJsonAsync();
        Assert.DoesNotContain("secret-label", server.Error);
    }

    [Fact]
    public async Task Mcp_stdout_contains_only_json_rpc()
    {
        await using var server = await fixture.ServerAsync("mcp");
        await server.InitializeAsync();
        var list = await server.RpcAsync(2, "tools/list", new { });
        Assert.Contains("ping", list.GetRawText());
        Assert.Contains("v1", (await server.CallAsync(3, "ping")).GetRawText());
        Assert.Contains("done", (await server.CallAsync(4, "noisy")).GetRawText());
        server.CloseInput();
        Assert.Equal(0, await server.WaitAsync());
        Assert.Null(await server.ReadLineAsync());
        Assert.All(server.Lines, line => Assert.Equal("2.0", JsonDocument.Parse(line).RootElement.GetProperty("jsonrpc").GetString()));
        Assert.DoesNotContain("noise-sentinel", string.Join('\n', server.Lines));
        Assert.Contains("noise-sentinel", server.Error);
    }

    [Theory]
    [InlineData("jsonl")]
    [InlineData("mcp")]
    public async Task Idle_exit_does_not_require_stdin_eof(string protocol)
    {
        await using (var idle = await fixture.ServerAsync(protocol, "1"))
        {
            Assert.Equal(0, await idle.WaitAsync());
        }
        await using var server = await fixture.ServerAsync(protocol, "1");
        if (protocol == "mcp")
        {
            await server.InitializeAsync();
        }
        var response = protocol == "mcp"
            ? server.CallAsync(2, "slow", new { millis = 2500 })
            : server.JsonAsync("""{"operation":"slow","inputs":{"millis":2500}}""");
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.False(server.HasExited);
        Assert.Contains("slept", (await response).GetRawText());
        Assert.Equal(0, await server.WaitAsync());
    }

    private static string? Output(JsonElement response) => response.GetProperty("output").GetString();

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Metadata("RepositoryRoot"), ".a", "serve-fixtures", Guid.NewGuid().ToString("N"));
        private string Work => Path.Combine(_root, "fixture");
        public string Entry => Path.Combine(_root, "live", "Fixture.dll");

        public async ValueTask InitializeAsync()
        {
            Directory.CreateDirectory(Work);
            await File.WriteAllTextAsync(Path.Combine(Work, "Directory.Build.props"), "<Project />", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(Work, "Directory.Packages.props"), "<Project />", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(Work, "Fixture.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                  <ItemGroup><ProjectReference Include="{Path.Combine(Metadata("RepositoryRoot"), "src", "DotNetAgentSurface.Hosting", "DotNetAgentSurface.Hosting.csproj")}" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(Work, "Program.cs"), Source, TestContext.Current.CancellationToken);
            var build = await BuildAsync(Work, Path.GetDirectoryName(Entry)!);
            Assert.True(build.ExitCode == 0, build.Error);
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return ValueTask.CompletedTask;
        }

        public string CopyForRebuild()
        {
            var copy = Path.Combine(_root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(copy);
            foreach (var name in new[] { "Directory.Build.props", "Directory.Packages.props", "Fixture.csproj", "Program.cs" })
                File.Copy(Path.Combine(Work, name), Path.Combine(copy, name));
            return copy;
        }

        public async Task<(int ExitCode, string Error)> BuildAsync(string work, string output)
        {
            await using var build = ProcessSession.StartDotnet(work, "build", "Fixture.csproj", "-o", output, "-nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:Configuration=" + Metadata("Configuration"));
            var stdout = build.ReadAllAsync();
            var code = await build.WaitAsync(TimeSpan.FromMinutes(3));
            return (code, await stdout + build.Error);
        }

        public async Task<string> PrepareAsync(string entry)
        {
            var destination = Path.Combine(_root, "snapshot-" + Guid.NewGuid().ToString("N"));
            await using var prepare = ProcessSession.Start(entry, "prepare-serve", destination);
            var output = prepare.ReadAllAsync();
            Assert.Equal(0, await prepare.WaitAsync());
            var staged = (await output).Trim();
            Assert.True(File.Exists(staged), prepare.Error);
            return staged;
        }

        public async Task<ProcessSession> ServerAsync(string protocol = "jsonl", string timeout = "30") =>
            ProcessSession.Start(await PrepareAsync(Entry), "serve", "--protocol", protocol, "--idle-timeout-seconds", timeout);

        private static string Metadata(string key) => typeof(ServeProcessEndToEndTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == key).Value!;

        private const string Source = """
            using DotNetAgentSurface.Core;
            using DotNetAgentSurface.Hosting;
            using Microsoft.Extensions.DependencyInjection;

            if (args[0] == "hold") { Console.WriteLine("holding"); await Task.Delay(20000); return 0; }
            if (args[0] == "prepare-serve") { Console.WriteLine(await AgentSurfaceCliHost.PrepareServeSnapshotAsync(typeof(Program).Assembly.Location, args[1])); return 0; }
            var accessor = new CliCredentialAccessor();
            var catalog = OperationCatalog.Discover(typeof(Ops));
            IServiceProvider Services() { Console.Error.WriteLine("graph-built"); return new ServiceCollection().AddSingleton(accessor).AddScoped<Ops>().AddScoped<Probe>().BuildServiceProvider(); }
            void Configure(AgentSurfaceCliHostOptions options)
            {
                var guard = new AgentSurfaceCliEnvironmentGuard { PinEnvironment = false };
                guard.RefusedEnvironments.Add("Production");
                options.Environment = guard;
                options.Credential = new() { Flag = "--token", Accessor = accessor };
            }
            if (args[0] == "run") return await AgentSurfaceCliHost.RunAsync(args[1..], catalog, Services, Configure);
            var protocol = args.Contains("mcp") ? AgentSurfaceCliServeProtocol.McpStdio : AgentSurfaceCliServeProtocol.JsonLines;
            var index = Array.IndexOf(args, "--idle-timeout-seconds");
            var timeout = index < 0 ? 30 : int.Parse(args[index + 1]);
            return await AgentSurfaceCliHost.ServeAsync([], catalog, Services, Configure, new() { Protocol = protocol, IdleTimeout = TimeSpan.FromSeconds(timeout) });

            public sealed class Probe { public string Id { get; } = Guid.NewGuid().ToString(); }
            public sealed class Ops(Probe probe, CliCredentialAccessor accessor)
            {
                [AgentOperation("ping", "Ping")]
                public string Ping() { Console.Error.WriteLine("ping-executed"); return "v1"; }
                [AgentOperation("scope-id", "Scope")]
                public string ScopeId() => probe.Id;
                [AgentOperation("slow", "Slow")]
                public async Task<string> Slow(int millis) { await Task.Delay(millis); return "slept"; }
                [AgentOperation("noisy", "Noisy")]
                public async Task<string> Noisy() { Console.Out.WriteLine("noise-sentinel"); await Task.Run(() => Console.Out.WriteLine("noise-sentinel")); return "done"; }
                [AgentOperation("wipe", "Wipe", SafetyLevel = AgentSafetyLevel.Dangerous)]
                public string Wipe() => "wiped";
                [AgentOperation("credential", "Credential")]
                public string Credential() => accessor.Credential is null ? "absent" : "present";
            }
            """;
    }

    public sealed class ProcessSession : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentQueue<string> _errors = new();
        private readonly Task _errorReader;
        private ProcessSession(Process process)
        {
            _process = process;
            _errorReader = Task.Run(async () => { while (await process.StandardError.ReadLineAsync() is { } line) _errors.Enqueue(line); });
        }
        public List<string> Lines { get; } = [];
        public string Error => string.Join(Environment.NewLine, _errors);
        public bool HasExited => _process.HasExited;
        public static ProcessSession Start(string entry, params string[] args) => StartIn("Development", entry, args);
        public static ProcessSession StartIn(string environment, string entry, params string[] args) => StartDotnet(Path.GetDirectoryName(entry)!, [entry, .. args], environment);
        public static ProcessSession StartDotnet(string directory, params string[] args) => StartDotnet(directory, args, "Development");
        private static ProcessSession StartDotnet(string directory, string[] args, string environment)
        {
            var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.Environment["DOTNET_ENVIRONMENT"] = environment;
            info.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
            foreach (var arg in args) info.ArgumentList.Add(arg);
            return new ProcessSession(Process.Start(info)!);
        }
        public async Task<string?> ReadLineAsync()
        {
            var line = await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (line is not null) Lines.Add(line);
            return line;
        }
        public Task<string> ReadAllAsync() => _process.StandardOutput.ReadToEndAsync();
        private async Task SendAsync(string line) { await _process.StandardInput.WriteLineAsync(line); await _process.StandardInput.FlushAsync(); }
        public async Task<JsonElement> JsonAsync(string request) { await SendAsync(request); return JsonDocument.Parse(Assert.IsType<string>(await ReadLineAsync())).RootElement.Clone(); }
        public async Task ExitJsonAsync() { Assert.Equal(0, (await JsonAsync("""{"command":"exit"}""")).GetProperty("exitCode").GetInt32()); Assert.Equal(0, await WaitAsync()); }
        public async Task InitializeAsync()
        {
            Assert.True((await RpcAsync(1, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } })).TryGetProperty("result", out _));
            await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }
        public Task<JsonElement> CallAsync(int id, string name, object? arguments = null) => RpcAsync(id, "tools/call", new { name, arguments = arguments ?? new { } });
        public async Task<JsonElement> RpcAsync(int id, string method, object parameters) => await JsonAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
        public void CloseInput() => _process.StandardInput.Close();
        public async Task<int> WaitAsync(TimeSpan? timeout = null) { await _process.WaitForExitAsync().WaitAsync(timeout ?? TimeSpan.FromSeconds(20)); await _errorReader.WaitAsync(TimeSpan.FromSeconds(5)); return _process.ExitCode; }
        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); }
            await _errorReader.WaitAsync(TimeSpan.FromSeconds(5));
            _process.Dispose();
        }
    }
}




