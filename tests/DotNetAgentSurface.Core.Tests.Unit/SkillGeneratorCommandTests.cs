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
