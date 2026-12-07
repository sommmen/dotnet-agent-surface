using DotNetAgentSurface.CommandLine;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class SkillGeneratorCommandTests : IDisposable
{
    private readonly string _outputDirectory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-skill-cmd-{Guid.NewGuid():N}");

    [Fact]
    public async Task Generate_creates_expected_files()
    {
        var catalog = CreateCatalog();

        var result = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(Path.Combine(_outputDirectory, "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(_outputDirectory, "references", "commands.md")));
        Assert.True(File.Exists(Path.Combine(_outputDirectory, "references", "schemas.json")));
    }

    [Fact]
    public async Task Generate_without_force_is_a_noop_when_already_current()
    {
        var catalog = CreateCatalog();
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var writtenAt = File.GetLastWriteTimeUtc(Path.Combine(_outputDirectory, "SKILL.md"));

        await Task.Delay(25, TestContext.Current.CancellationToken);
        var result = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("already current", result.Output);
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(Path.Combine(_outputDirectory, "SKILL.md")));
    }

    [Fact]
    public async Task Generate_with_force_regenerates_even_when_current()
    {
        var catalog = CreateCatalog();
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var writtenAt = File.GetLastWriteTimeUtc(Path.Combine(_outputDirectory, "SKILL.md"));

        await Task.Delay(25, TestContext.Current.CancellationToken);
        var result = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory, "--force"], catalog, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.GetLastWriteTimeUtc(Path.Combine(_outputDirectory, "SKILL.md")) >= writtenAt);
    }

    [Fact]
    public async Task Check_exits_zero_when_current_and_nonzero_when_stale_or_missing()
    {
        var catalog = CreateCatalog();

        var missing = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(0, missing.ExitCode);
        Assert.Contains("missing or stale", missing.Error);

        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var current = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, current.ExitCode);

        File.AppendAllText(Path.Combine(_outputDirectory, "SKILL.md"), "stale");
        var stale = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(0, stale.ExitCode);
    }

    [Fact]
    public async Task Malformed_arguments_return_usage_error()
    {
        var catalog = CreateCatalog();

        var unknownVerb = await SkillGeneratorCommand.ExecuteAsync(["publish"], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, unknownVerb.ExitCode);

        var unknownFlag = await SkillGeneratorCommand.ExecuteAsync(["generate", "--bogus"], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, unknownFlag.ExitCode);

        var missingValue = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output"], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, missingValue.ExitCode);
    }

    [Fact]
    public async Task Generate_passes_generation_options_through_to_the_generator()
    {
        var catalog = CreateCatalog();
        var options = new SkillGenerationOptions("custom-skill", "Custom skill description", "custom-cli");

        var result = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var skill = File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md"));
        Assert.Contains("custom-skill", skill);
        Assert.Contains("Custom skill description", skill);
        Assert.Contains("custom-cli", skill);
    }

    [Fact]
    public async Task Check_honors_generation_options_when_determining_currency()
    {
        var catalog = CreateCatalog();
        var options = new SkillGenerationOptions("custom-skill", "Custom skill description", "custom-cli");
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);

        var matchingOptions = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, matchingOptions.ExitCode);

        var defaultOptions = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(0, defaultOptions.ExitCode);
    }

    [Fact]
    public async Task Generate_keeps_authored_region_and_description_and_check_ignores_them()
    {
        var catalog = CreateCatalog();
        var options = new SkillGenerationOptions("opg-jobs", "Generated description.", "opg-jobs");
        var skillPath = Path.Combine(_outputDirectory, "SKILL.md");
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);

        var generated = File.ReadAllText(skillPath);
        var regionStart = generated.IndexOf("<!-- agent-surface:authored -->", StringComparison.Ordinal);
        var regionEnd = generated.IndexOf("<!-- /agent-surface:authored -->", StringComparison.Ordinal);
        Assert.True(regionStart > generated.IndexOf("Use this skill", StringComparison.Ordinal));
        Assert.True(regionEnd > regionStart);
        Assert.True(regionEnd < generated.IndexOf("## Command index", StringComparison.Ordinal));

        var authored = generated
            .Insert(regionEnd, "## Environment\n\nOnly run against Development.\n")
            .Replace("description: \"Generated description.\"", "description: \"Run OPG background jobs locally. Use when asked to run a job.\" # agent-surface:authored");
        File.WriteAllText(skillPath, authored);

        var check = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(check.ExitCode == 0, check.Output + check.Error);

        var changedOptions = new SkillGenerationOptions("opg-jobs", "Generated description.", "opg-jobs-v2");
        var stale = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, generationOptions: changedOptions, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, stale.ExitCode);

        var regenerate = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, generationOptions: changedOptions, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, regenerate.ExitCode);
        var regenerated = File.ReadAllText(skillPath);
        Assert.Contains("## Environment\n\nOnly run against Development.\n", regenerated);
        Assert.Contains("description: \"Run OPG background jobs locally. Use when asked to run a job.\" # agent-surface:authored", regenerated);
        Assert.DoesNotContain("Generated description.", regenerated);
        Assert.Contains("opg-jobs-v2", regenerated);
    }

    [Fact]
    public async Task Generate_writes_lf_only_and_check_accepts_lf_and_crlf_copies()
    {
        var catalog = CreateCategorizedCatalog();
        var options = new SkillGenerationOptions("opg-jobs", "Runs jobs.", "opg-jobs", categoryShardThreshold: 1);
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);

        var files = Directory.GetFiles(_outputDirectory, "*", SearchOption.AllDirectories);
        Assert.Contains(files, static file => file.Contains(Path.Combine("references", "commands") + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        Assert.All(files, static file => Assert.DoesNotContain('\r', File.ReadAllText(file)));

        var skillPath = Path.Combine(_outputDirectory, "SKILL.md");
        File.WriteAllText(skillPath, File.ReadAllText(skillPath).Replace("<!-- /agent-surface:authored -->", "Only run against Development.\n<!-- /agent-surface:authored -->"));

        foreach (var lineEnding in new[] { "\r\n", "\n" })
        {
            foreach (var file in files)
            {
                File.WriteAllText(file, File.ReadAllText(file).Replace("\r\n", "\n").Replace("\n", lineEnding));
            }

            var check = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(check.ExitCode == 0, $"{lineEnding.Length}: {check.Output}{check.Error}");
        }

        foreach (var file in files)
        {
            File.WriteAllText(file, File.ReadAllText(file).Replace("\n", "\r\n"));
        }

        var regenerate = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory, "--force"], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, regenerate.ExitCode);
        var regenerated = File.ReadAllText(skillPath);
        Assert.DoesNotContain('\r', regenerated);
        Assert.Contains("Only run against Development.\n<!-- /agent-surface:authored -->", regenerated);
    }

    private static OperationCatalog CreateCategorizedCatalog() =>
        new OperationCatalogBuilder()
            .Add("index-products-job", "Indexes products.", (Func<bool, string>)(dryRun => $"dry-run={dryRun}"), registration =>
            {
                registration.Category = "jobs";
                registration.Examples.Add("--dry-run");
            })
            .Add("purge-cache", "Purges the cache.", (Func<string>)(() => "purged"), registration => registration.Category = "admin")
            .Build();

    [Fact]
    public async Task Generate_refuses_to_overwrite_an_unterminated_authored_region()
    {
        var catalog = CreateCatalog();
        var skillPath = Path.Combine(_outputDirectory, "SKILL.md");
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var generated = File.ReadAllText(skillPath);
        const string end = "<!-- /agent-surface:authored -->";
        string[] brokenVariants =
        [
            generated.Replace(end, "Guidance."),
            generated.Replace(end, end + "\nMore guidance.\n" + end),
            end + "\nEarly guidance.\n" + generated,
        ];

        foreach (var broken in brokenVariants)
        {
            File.WriteAllText(skillPath, broken);

            var result = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory, "--force"], catalog, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("agent-surface:authored", result.Error);
            Assert.Equal(broken, File.ReadAllText(skillPath));
        }
    }

    [Fact]
    public async Task Skill_verb_prefix_is_accepted()
    {
        var catalog = CreateCatalog();

        Assert.True(SkillGeneratorCommand.CanHandle(["skill", "generate"]));
        Assert.False(SkillGeneratorCommand.CanHandle(["skill"]));
        var generate = await SkillGeneratorCommand.ExecuteAsync(["skill", "generate", "--out-dir", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var check = await SkillGeneratorCommand.ExecuteAsync(["skill", "check", "--out-dir", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(generate.ExitCode == 0, generate.Error);
        Assert.True(check.ExitCode == 0, check.Error);
    }

    [Fact]
    public async Task Generated_examples_with_a_command_prefix_run_through_the_adapter()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("index-products-job", "Indexes products.", (Func<bool, string>)(dryRun => $"dry-run={dryRun}"), registration =>
            {
                registration.Category = "jobs";
                registration.Examples.Add("--dry-run");
            })
            .Build();
        var options = new SkillGenerationOptions("opg-jobs", "Runs jobs.", "opg-jobs") { CommandPrefix = "opg-jobs" };
        await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, generationOptions: options, cancellationToken: TestContext.Current.CancellationToken);

        var example = File.ReadAllLines(Path.Combine(_outputDirectory, "SKILL.md"))
            .Single(static line => line.StartsWith("- `opg-jobs ", StringComparison.Ordinal))
            .Trim('-', ' ', '`');
        Assert.Equal("opg-jobs jobs index-products-job --dry-run", example);

        var result = await new OperationCommandLineAdapter(catalog, new OperationInvoker(new EmptyServices()))
            .ExecuteAsync(example.Split(' ').Skip(1).ToArray(), TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Contains("dry-run=True", result.Output);
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    [Fact]
    public void CanHandle_recognizes_generate_and_check_but_not_help()
    {
        Assert.True(SkillGeneratorCommand.CanHandle(["generate"]));
        Assert.True(SkillGeneratorCommand.CanHandle(["check", "--output", "dir"]));
        Assert.False(SkillGeneratorCommand.CanHandle(["--help"]));
        Assert.False(SkillGeneratorCommand.CanHandle(["some-operation"]));
    }

    [Fact]
    public async Task Generate_and_check_report_empty_description_diagnostics_as_warnings_without_changing_exit_codes()
    {
        var catalog = OperationCatalog.Discover(typeof(UndocumentedOperations));

        var generated = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var current = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var noop = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(_outputDirectory, "SKILL.md"));
        var stale = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, generated.ExitCode);
        Assert.Equal(0, current.ExitCode);
        Assert.Equal(0, noop.ExitCode);
        Assert.Equal(1, stale.ExitCode);
        foreach (var result in new[] { generated, current, noop })
        {
            Assert.Equal("warning DAS001: Operation 'undocumented' has an empty resolved description.", result.Error);
        }

        Assert.StartsWith("Skill reference in", stale.Error);
        Assert.EndsWith("warning DAS001: Operation 'undocumented' has an empty resolved description.", stale.Error);
    }

    [Fact]
    public async Task Generate_and_check_emit_no_warnings_for_a_fully_documented_catalog()
    {
        var catalog = CreateCatalog();

        var generated = await SkillGeneratorCommand.ExecuteAsync(["generate", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);
        var current = await SkillGeneratorCommand.ExecuteAsync(["check", "--output", _outputDirectory], catalog, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(generated.Error);
        Assert.Null(current.Error);
    }

    public void Dispose()
    {
        if (Directory.Exists(_outputDirectory))
        {
            Directory.Delete(_outputDirectory, recursive: true);
        }
    }

    private static OperationCatalog CreateCatalog() => OperationCatalog.Discover(typeof(ReferenceOperations));

    private sealed class UndocumentedOperations
    {
        [AgentOperation("undocumented")]
        public string Undocumented() => "x";
    }

    private sealed class ReferenceOperations
    {
        [AgentOperation("greet", "Greets a person")]
        public string Greet(string name) => $"Hello, {name}";
    }
}
