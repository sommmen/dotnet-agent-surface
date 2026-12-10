using System.Text.Json;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hangfire.Tests.Unit;

public sealed class HangfireDerivedWorkflowTestsTests
{
    private static readonly Type[] BaseTypes = [typeof(ShopJobBase<>), typeof(ShopJobBase<,>)];

    private static ServiceProvider BuildServices() =>
        new ServiceCollection()
            .AddScoped<ScopedRepository>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    private static Func<IServiceProvider> FactoryFor(IServiceProvider services) => () => services;

    private static OperationCatalog BuildCatalog(Func<IServiceProvider> services) =>
        new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(services, [typeof(ShopJobBase<>).Assembly], BaseTypes, options => options.Category = "jobs")
            .Build();

    private static async Task<CommandLineExecutionResult> RunAsync(OperationCatalog catalog, IServiceProvider services, params string[] args) =>
        await new OperationCommandLineAdapter(catalog, new OperationInvoker(services, policies: [new DangerousOperationConfirmationPolicy()]))
            .ExecuteAsync(args, TestContext.Current.CancellationToken);

    [Fact]
    public void Description_factory_sets_job_descriptions_and_falls_back_to_the_default_text()
    {
        var xmlPath = Path.Combine(Path.GetTempPath(), $"jobs-{Guid.NewGuid():N}.xml");
        File.WriteAllText(xmlPath,
            $"<doc><members><member name=\"T:{typeof(IndexProductsJob).FullName}\"><summary>\n  Rebuilds the product\n  search index.\n</summary></member></members></doc>");
        try
        {
            var documentation = new XmlOperationDocumentationSource(xmlPath);
            var catalog = new OperationCatalogBuilder()
                .RegisterDerivedWorkflowTests(() => throw new InvalidOperationException("not needed"), [typeof(ShopJobBase<>).Assembly], BaseTypes, options =>
                {
                    options.Category = "jobs";
                    options.DescriptionFactory = documentation.GetSummary;
                })
                .Build();

            Assert.Equal("Rebuilds the product search index.", catalog.Operations.Single(static operation => operation.Name == "index-products-job").Description);
            Assert.Equal(
                $"Runs {typeof(IndexStoreProductsJob).FullName} directly and captures its log transcript.",
                catalog.Operations.Single(static operation => operation.Name == "index-store-products-job").Description);
        }
        finally
        {
            File.Delete(xmlPath);
        }
    }

    [Fact]
    public void Discovers_concrete_subclasses_of_open_generic_bases_without_markers()
    {
        var catalog = BuildCatalog(() => throw new InvalidOperationException("not needed"));

        Assert.Equal(
            ["failing-progress-job", "failing-shop-job", "index-products-job", "index-store-products-job", "intermediate-derived-job", "progress-only-job", "recalculate-costs-job", "scalar-options-job"],
            catalog.Operations.Select(static operation => operation.Name).Order(StringComparer.Ordinal));
        Assert.All(catalog.Operations, static operation => Assert.Equal("jobs", operation.Category));
    }

    [Fact]
    public void Ignores_the_protected_abstract_overload_and_exposes_options_members()
    {
        var catalog = BuildCatalog(() => throw new InvalidOperationException("not needed"));

        var parameterless = catalog.Operations.Single(static operation => operation.Name == "index-products-job");
        Assert.DoesNotContain(parameterless.Parameters, static parameter => !parameter.IsAmbient);

        var withOptions = catalog.Operations.Single(static operation => operation.Name == "index-store-products-job");
        var inputs = withOptions.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
        Assert.Equal(["storeId", "dryRun"], inputs.Select(static parameter => parameter.Name));
        Assert.True(inputs[0].IsRequired);
        Assert.False(inputs[1].IsRequired);
    }

    [Fact]
    public async Task Help_and_skill_generation_never_build_the_service_provider()
    {
        var built = 0;
        var catalog = BuildCatalog(() =>
        {
            built++;
            throw new InvalidOperationException("graph must not be built");
        });
        var outDir = Path.Combine(Path.GetTempPath(), "derived-workflow-skill-" + Guid.NewGuid().ToString("N"));

        try
        {
            var help = await RunAsync(catalog, new ServiceCollection().BuildServiceProvider(), "jobs", "--help");
            var jobHelp = await RunAsync(catalog, new ServiceCollection().BuildServiceProvider(), "jobs", "index-store-products-job", "--help");
            var skill = await SkillGeneratorCommand.ExecuteAsync(["generate", "--out-dir", outDir], catalog, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(0, help.ExitCode);
            Assert.Contains("index-products-job", help.Output);
            Assert.Equal(0, jobHelp.ExitCode);
            Assert.Contains("--store-id", jobHelp.Output);
            Assert.Contains("--dry-run", jobHelp.Output);
            Assert.Equal(0, skill.ExitCode);
            Assert.Equal(0, built);
        }
        finally
        {
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Runs_the_job_in_its_own_scope_with_scoped_dependencies_and_hangfire_console()
    {
        await using var services = BuildServices();
        var built = 0;
        var factory = FactoryFor(services);
        var catalog = BuildCatalog(() =>
        {
            built++;
            return factory();
        });
        ScopedRepository.Reset();

        var first = await RunAsync(catalog, services, "jobs", "index-products-job", "--confirm");
        var second = await RunAsync(catalog, services, "jobs", "index-products-job", "--confirm");

        Assert.True(first.ExitCode == 0, first.Error);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("Succeeded", first.Output);
        Assert.Contains("Indexed products with repository", first.Output);
        Assert.Contains("Starting background job IndexProductsJob", first.Output);
        Assert.Equal(1, built);
        Assert.Equal(2, ScopedRepository.Created);
        Assert.Equal(2, ScopedRepository.Disposed);
    }

    [Fact]
    public async Task Binds_options_flags_into_the_options_record()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));
        var storeId = Guid.NewGuid();

        var result = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--store-id", storeId.ToString(), "--dry-run", "false", "--confirm");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Contains($"store {storeId} dryRun False", result.Output);
    }

    [Fact]
    public async Task Binds_the_whole_options_object_from_one_json_flag_and_explicit_flags_win()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));
        var storeId = Guid.NewGuid();
        var json = $"{{\"storeId\":\"{storeId}\",\"dryRun\":false}}";

        var whole = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--workflow-options", json, "--confirm");
        var overridden = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--workflow-options=" + json, "--dry-run", "true", "--confirm");
        var help = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--help");

        Assert.True(whole.ExitCode == 0, whole.Error);
        Assert.Contains($"store {storeId} dryRun False", whole.Output);
        Assert.Contains($"store {storeId} dryRun True", overridden.Output);
        Assert.Contains("--workflow-options <json>", help.Output);
    }

    [Fact]
    public async Task Rejects_an_options_flag_that_is_not_a_json_object_or_has_unknown_properties()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var notObject = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--workflow-options", "[1]", "--confirm");
        var unknown = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--workflow-options", "{\"nope\":1}", "--confirm");

        Assert.Equal(2, notObject.ExitCode);
        Assert.Contains("Expected a JSON object", notObject.Error);
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("Unknown property 'nope'", unknown.Error);
    }

    [Fact]
    public async Task Binds_settable_class_options_with_defaults()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var result = await RunAsync(catalog, services, "jobs", "recalculate-costs-job", "--confirm");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Contains("dryRun True", result.Output);
    }

    [Fact]
    public async Task Missing_required_option_is_a_usage_error()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var result = await RunAsync(catalog, services, "jobs", "index-store-products-job", "--confirm");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--store-id", result.Error);
    }

    [Fact]
    public async Task Unsuccessful_run_exits_one_with_status_error_and_transcript()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var result = await RunAsync(catalog, services, "jobs", "failing-shop-job", "--confirm");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("status: Failed", result.Error);
        Assert.Contains("InvalidOperationException: store is closed", result.Error);
        Assert.Contains("Starting background job FailingShopJob", result.Error);
    }

    [Fact]
    public async Task Unsuccessful_run_returns_the_result_when_failing_is_disabled()
    {
        await using var services = BuildServices();
        var catalog = new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(FactoryFor(services), [typeof(ShopJobBase<>).Assembly], BaseTypes, options => options.FailOnUnsuccessful = false)
            .Build();
        var operation = catalog.Operations.Single(static operation => operation.Name == "failing-shop-job");

        var invocation = await new OperationInvoker(services, policies: [new DangerousOperationConfirmationPolicy((_, _, _) => ValueTask.FromResult(true))])
            .InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        var result = Assert.IsType<HangfireWorkflowTestResult>(invocation.Value);
        Assert.Equal(HangfireWorkflowTestStatus.Failed, result.Status);
    }

    [Fact]
    public void Mcp_schema_for_an_options_job_is_flat()
    {
        var catalog = BuildCatalog(() => throw new InvalidOperationException("not needed"));
        var operation = catalog.Operations.Single(static operation => operation.Name == "index-store-products-job");

        using var schema = new OperationSchemaGenerator().GenerateInputSchema(operation);

        Assert.Equal(["storeId", "dryRun"], schema.RootElement.GetProperty("properties").EnumerateObject().Select(static property => property.Name));
        Assert.Equal(["storeId"], schema.RootElement.GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
    }

    [Fact]
    public async Task Scalar_options_type_keeps_a_single_workflow_options_input()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));
        var operation = catalog.Operations.Single(static operation => operation.Name == "scalar-options-job");
        Assert.Equal(["workflowOptions"], operation.Parameters.Where(static parameter => !parameter.IsAmbient).Select(static parameter => parameter.Name));
        var id = Guid.NewGuid();

        var result = await RunAsync(catalog, services, "jobs", "scalar-options-job", "--workflow-options", id.ToString(), "--confirm");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Contains($"scalar {id}", result.Output);
    }

    [Fact]
    public async Task Toon_output_renders_the_transcript_as_one_row_per_log_entry()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));
        var adapter = new OperationCommandLineAdapter(
            catalog,
            new OperationInvoker(services, policies: [new DangerousOperationConfirmationPolicy()]),
            new ToonAgentOutputRenderer());

        var result = await adapter.ExecuteAsync(["jobs", "index-products-job", "--confirm"], TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Contains("Status: Succeeded", result.Output);
        Assert.DoesNotContain("\\r\\n", result.Output);
        Assert.DoesNotContain("\\n", result.Output);
        var lines = result.Output.Split('\n');
        var header = Assert.Single(lines, static line => line.StartsWith("Transcript[3]{"));
        Assert.All(["Timestamp", "Level", "Category", "Message"], field => Assert.Contains(field, header));
        Assert.Contains(lines, static line => line.Contains("Information") && line.Contains("Starting background job IndexProductsJob"));
        Assert.Contains(lines, static line => line.Contains("Finished background job IndexProductsJob"));
        Assert.StartsWith("Transcript[", lines.Last(static line => !line.StartsWith(' ') && line.Length > 0));
    }

    [Fact]
    public async Task Json_output_renders_the_transcript_as_an_array_of_entries()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var result = await RunAsync(catalog, services, "jobs", "index-products-job", "--confirm", "--output", "json");

        Assert.True(result.ExitCode == 0, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var transcript = document.RootElement.GetProperty("Transcript");
        Assert.Equal(JsonValueKind.Array, transcript.ValueKind);
        var first = transcript[0];
        Assert.Equal("Information", first.GetProperty("Level").GetString());
        Assert.Contains("Starting background job IndexProductsJob", first.GetProperty("Message").GetString());
        Assert.EndsWith("IndexProductsJob", first.GetProperty("Category").GetString());
    }

    private static async Task<HangfireWorkflowTestResult> InvokeResultAsync(IServiceProvider services, string job)
    {
        var catalog = new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(FactoryFor(services), [typeof(ShopJobBase<>).Assembly], BaseTypes, options => options.FailOnUnsuccessful = false)
            .Build();
        var operation = catalog.Operations.Single(operation => operation.Name == job);

        var invocation = await new OperationInvoker(services, policies: [new DangerousOperationConfirmationPolicy((_, _, _) => ValueTask.FromResult(true))])
            .InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        return Assert.IsType<HangfireWorkflowTestResult>(invocation.Value);
    }

    [Fact]
    public async Task Progress_bars_are_reported_with_name_final_value_and_update_count_without_any_ilogger_call_from_the_job()
    {
        await using var services = BuildServices();

        var result = await InvokeResultAsync(services, "progress-only-job");

        Assert.Equal(HangfireWorkflowTestStatus.Succeeded, result.Status);
        Assert.Equal(
            [new HangfireWorkflowProgressEntry("import", 100, 4), new HangfireWorkflowProgressEntry("bar-2", 50, 2)],
            result.Progress);
        Assert.Equal(["Starting background job ProgressOnlyJob", "Finished background job ProgressOnlyJob"], result.Transcript.Select(static entry => entry.Message));
    }

    [Fact]
    public async Task A_failed_run_still_reports_the_progress_reached_and_leaves_console_text_out_of_the_transcript()
    {
        await using var services = BuildServices();

        var result = await InvokeResultAsync(services, "failing-progress-job");

        Assert.Equal(HangfireWorkflowTestStatus.Failed, result.Status);
        Assert.Equal([new HangfireWorkflowProgressEntry("export", 40, 2)], result.Progress);
        Assert.DoesNotContain("console only line", result.TranscriptText);
    }

    [Fact]
    public async Task The_failure_message_lists_the_progress_reached()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var result = await RunAsync(catalog, services, "jobs", "failing-progress-job", "--confirm");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("progress:", result.Error);
        Assert.Contains("export: 40 (2 updates)", result.Error);
    }

    [Fact]
    public async Task A_job_without_progress_bars_reports_an_empty_progress_list()
    {
        await using var services = BuildServices();

        var result = await InvokeResultAsync(services, "intermediate-derived-job");

        Assert.Equal(HangfireWorkflowTestStatus.Succeeded, result.Status);
        Assert.Empty(result.Progress);
    }

    [Fact]
    public void Hangfire_console_1_4_3_internals_match_the_layout_the_progress_capture_reads()
    {
        Assert.True(
            HangfireConsoleProgress.IsCompatible(typeof(global::Hangfire.Console.ConsoleExtensions).Assembly),
            "Hangfire.Console changed the internals that progress capture reads by reflection; update HangfireConsoleProgress.");
        Assert.False(HangfireConsoleProgress.IsCompatible(typeof(object).Assembly));
        Assert.False(HangfireConsoleProgress.IsCompatible(null));
    }

    [Fact]
    public async Task Toon_output_renders_the_progress_as_a_table_of_at_most_four_columns_before_the_transcript()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));
        var adapter = new OperationCommandLineAdapter(
            catalog,
            new OperationInvoker(services, policies: [new DangerousOperationConfirmationPolicy()]),
            new ToonAgentOutputRenderer());

        var result = await adapter.ExecuteAsync(["jobs", "progress-only-job", "--confirm"], TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Error);
        var lines = result.Output.Split('\n');
        var header = Assert.Single(lines, static line => line.StartsWith("Progress[2]{"));
        Assert.Equal("Progress[2]{Name,Value,Updates}:", header.TrimEnd());
        Assert.Contains(lines, static line => line.Contains("import") && line.Contains("100") && line.Contains('4'));
        Assert.Contains(lines, static line => line.Contains("bar-2") && line.Contains("50"));
        Assert.True(Array.IndexOf(lines, header) < Array.FindIndex(lines, static line => line.StartsWith("Transcript[")));
        Assert.StartsWith("Transcript[", lines.Last(static line => !line.StartsWith(' ') && line.Length > 0));
    }

    [Fact]
    public async Task Json_output_renders_the_progress_as_an_array_of_entries_before_the_transcript()
    {
        await using var services = BuildServices();
        var catalog = BuildCatalog(FactoryFor(services));

        var result = await RunAsync(catalog, services, "jobs", "progress-only-job", "--confirm", "--output", "json");

        Assert.True(result.ExitCode == 0, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var progress = document.RootElement.GetProperty("Progress");
        Assert.Equal(JsonValueKind.Array, progress.ValueKind);
        Assert.Equal("import", progress[0].GetProperty("Name").GetString());
        Assert.Equal(100, progress[0].GetProperty("Value").GetDouble());
        Assert.Equal(4, progress[0].GetProperty("Updates").GetInt32());
        Assert.Equal("Transcript", document.RootElement.EnumerateObject().Last().Name);
    }
    [Fact]
    public void Rejects_an_empty_base_type_list()
    {
        Assert.Throws<ArgumentException>(() => new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(() => throw new InvalidOperationException(), [typeof(ShopJobBase<>).Assembly], []));
    }
}
