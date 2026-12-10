using System.Diagnostics;
using System.Reflection;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

/// <summary>
/// Builds a tiny host that imports the shipped <c>buildTransitive</c> targets with <c>AgentSurfaceSkillCheck=true</c>
/// and a stale committed skill, then asserts the documented ways in and out of the stale-skill-blocks-generate trap.
/// </summary>
public sealed class SkillCheckBuildTests(SkillCheckBuildTests.HostFixture host) : IClassFixture<SkillCheckBuildTests.HostFixture>
{
    [Fact]
    public async Task Default_severity_fails_the_build_and_names_both_escape_hatches()
    {
        host.MakeSkillStale();

        var result = await host.BuildAsync(TestContext.Current.CancellationToken);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("is missing or stale", result.Output);
        Assert.Contains("-p:AgentSurfaceSkillGenerate=true", result.Output);
        Assert.Contains("-p:AgentSurfaceSkillCheck=false", result.Output);
        Assert.Contains("dotnet run -p:AgentSurfaceSkillCheck=false -- generate --out-dir", result.Output);
    }

    [Fact]
    public async Task Disabling_the_check_for_one_invocation_builds_and_leaves_the_skill_alone()
    {
        host.MakeSkillStale();

        var result = await host.BuildAsync(TestContext.Current.CancellationToken, "-p:AgentSurfaceSkillCheck=false");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(HostFixture.StaleSkillText, host.ReadSkill());
    }

    [Fact]
    public async Task Generate_wins_over_the_check_regenerates_the_skill_and_builds()
    {
        host.MakeSkillStale();

        var generated = await host.BuildAsync(TestContext.Current.CancellationToken, "-p:AgentSurfaceSkillGenerate=true");

        Assert.True(generated.ExitCode == 0, generated.Output);
        Assert.NotEqual(HostFixture.StaleSkillText, host.ReadSkill());
        Assert.True(File.Exists(host.SkillPath("references", "commands.md")));

        var checkedAgain = await host.BuildAsync(TestContext.Current.CancellationToken);

        Assert.True(checkedAgain.ExitCode == 0, checkedAgain.Output);
    }

    [Fact]
    public async Task Warning_severity_builds_and_reports_the_stale_skill_as_a_warning()
    {
        host.MakeSkillStale();

        var result = await host.BuildAsync(TestContext.Current.CancellationToken, "-p:AgentSurfaceSkillCheckSeverity=warning");

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("warning", result.Output);
        Assert.Contains("Run 'generate'", result.Output);
        Assert.Contains("0 Error(s)", result.Output);
    }

    [Fact]
    public async Task Unknown_severity_fails_the_build_with_a_clear_message()
    {
        host.MakeSkillStale();

        var result = await host.BuildAsync(TestContext.Current.CancellationToken, "-p:AgentSurfaceSkillCheckSeverity=fatal");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("AgentSurfaceSkillCheckSeverity", result.Output);
        Assert.Contains("'fatal'", result.Output);
        Assert.Contains("error", result.Output);
        Assert.Contains("warning", result.Output);
    }

    public sealed class HostFixture : IDisposable
    {
        public const string StaleSkillText = "stale";

        private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"agent-surface-skill-check-{Guid.NewGuid():N}");

        public HostFixture()
        {
            Directory.CreateDirectory(_directory);
            var root = Metadata("RepositoryRoot");
            File.Copy(Path.Combine(root, "global.json"), Path.Combine(_directory, "global.json"));
            File.WriteAllText(Path.Combine(_directory, "StaleHost.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <AgentSurfaceSkillCheck>true</AgentSurfaceSkillCheck>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{Path.Combine(root, "src", "DotNetAgentSurface.Core", "DotNetAgentSurface.Core.csproj")}" />
                    <ProjectReference Include="{Path.Combine(root, "src", "DotNetAgentSurface.CommandLine", "DotNetAgentSurface.CommandLine.csproj")}" />
                  </ItemGroup>
                  <Import Project="{Path.Combine(root, "src", "DotNetAgentSurface.CommandLine", "buildTransitive", "DotNetAgentSurface.CommandLine.targets")}" />
                </Project>
                """);
            File.WriteAllText(Path.Combine(_directory, "Program.cs"), """
                using DotNetAgentSurface.CommandLine;
                using DotNetAgentSurface.Core;

                var catalog = OperationCatalog.Discover(typeof(Greeter));
                var result = await SkillGeneratorCommand.ExecuteAsync(args, catalog);
                Console.Out.Write(result.Output);
                if (result.Error is not null)
                {
                    Console.Error.WriteLine(result.Error);
                }

                return result.ExitCode;

                public sealed class Greeter
                {
                    [AgentOperation("greet", "Greets someone by name.")]
                    public string Greet(string name) => $"Hello {name}";
                }
                """);
        }

        public string SkillPath(params string[] segments) => Path.Combine([_directory, "skill", .. segments]);

        public void MakeSkillStale()
        {
            if (Directory.Exists(SkillPath()))
            {
                Directory.Delete(SkillPath(), recursive: true);
            }

            Directory.CreateDirectory(SkillPath());
            File.WriteAllText(SkillPath("SKILL.md"), StaleSkillText);
        }

        public string ReadSkill() => File.ReadAllText(SkillPath("SKILL.md"));

        public async Task<BuildResult> BuildAsync(CancellationToken cancellationToken, params string[] extraArguments)
        {
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = _directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[] { "build", "StaleHost.csproj", "-nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:Configuration=" + Metadata("Configuration") })
            {
                startInfo.ArgumentList.Add(argument);
            }

            // Forward the properties that change the restore graph of the referenced src projects, so the nested restore matches the outer build.
            foreach (var name in new[] { "UseLowestSupportedDependencies", "NuGetAudit" })
            {
                if (Metadata(name) is { Length: > 0 } value)
                {
                    startInfo.ArgumentList.Add($"-p:{name}={value}");
                }
            }

            foreach (var argument in extraArguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(BuildTimeout);
            using var process = Process.Start(startInfo)!;
            using var killOnCancel = timeout.Token.Register(static state => KillTree((Process)state!), process);
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                KillTree(process);
                var partial = await DrainAsync(stdout) + await DrainAsync(stderr);
                throw new TimeoutException($"The build did not finish within {BuildTimeout}. Partial output:{Environment.NewLine}{partial}");
            }

            return new BuildResult(process.ExitCode, await stdout + await stderr);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static async Task<string> DrainAsync(Task<string> read)
        {
            try
            {
                return await read.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                return string.Empty;
            }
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

        private static string Metadata(string key) => typeof(SkillCheckBuildTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == key).Value!;
    }

    public sealed record BuildResult(int ExitCode, string Output);
}
