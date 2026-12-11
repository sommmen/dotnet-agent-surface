using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hangfire.Tests.ForkJobs;
using Hangfire;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hangfire.Tests.Unit;

public sealed class HangfireForkAndRecurringRunTests
{
    private static OperationCatalog BuildForkCatalog(Action<HangfireWorkflowTestRegistrationOptions>? configure = null) =>
        new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(
                () => new ServiceCollection().BuildServiceProvider(),
                [typeof(ForkConsoleJob).Assembly],
                [typeof(ForkJobBase<>)],
                options =>
                {
                    options.Category = "jobs";
                    options.MethodSelector = static type => type.GetMethod("Run");
                    configure?.Invoke(options);
                })
            .Build();

    private static async Task<HangfireWorkflowTestResult> InvokeAsync(OperationCatalog catalog, string name, string inputsJson = "{}")
    {
        var invocation = await new OperationInvoker(new ServiceCollection().BuildServiceProvider(), policies: [new DangerousOperationConfirmationPolicy()]).InvokeAsync(
            catalog.Operations.Single(operation => operation.Name == name),
            Inputs(inputsJson),
            TestContext.Current.CancellationToken,
            OperationConfirmation.Confirmed);
        Assert.True(invocation.Succeeded, invocation.Error);
        return Assert.IsType<HangfireWorkflowTestResult>(invocation.Value);
    }

    private static Dictionary<string, System.Text.Json.JsonElement> Inputs(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(json)!;

    [Fact]
    public void Both_console_assemblies_are_loaded_side_by_side_and_match_the_progress_layout()
    {
        var fork = HangfireConsoleProgress.FindAssembly(assemblyName: "IdentityStream.Hangfire.Console");
        var original = HangfireConsoleProgress.FindAssembly(assemblyName: "Hangfire.Console");

        Assert.NotNull(fork);
        Assert.NotNull(original);
        Assert.NotSame(fork, original);
        Assert.True(HangfireConsoleProgress.IsCompatible(fork), "IdentityStream.Hangfire.Console changed the internals that progress capture reads by reflection.");
        Assert.Null(HangfireConsoleProgress.FindAssembly(assemblyName: "No.Such.Console"));
    }

    [Fact]
    public void The_console_assembly_follows_the_job_type_references()
    {
        Assert.Equal("IdentityStream.Hangfire.Console", HangfireConsoleProgress.FindAssembly(typeof(ForkConsoleJob))?.GetName().Name);
        Assert.Equal("Hangfire.Console", HangfireConsoleProgress.FindAssembly(typeof(ProgressOnlyJob))?.GetName().Name);
        Assert.Equal("IdentityStream.Hangfire.Console", HangfireConsoleProgress.FindAssembly(typeof(object))?.GetName().Name);
    }

    [Fact]
    public async Task A_job_compiled_against_the_fork_writes_to_the_console_without_throwing_and_reports_progress()
    {
        var result = await InvokeAsync(BuildForkCatalog(), "fork-console-job", """{"batchSize":25}""");

        Assert.Equal(HangfireWorkflowTestStatus.Succeeded, result.Status);
        Assert.Equal([new HangfireWorkflowProgressEntry("fork-import", 100, 3)], result.Progress);
        Assert.Contains("Batch size 25", result.TranscriptText);
    }

    [Fact]
    public async Task A_console_assembly_chosen_by_the_host_overrides_detection()
    {
        var wrong = await InvokeAsync(BuildForkCatalog(options => { options.ConsoleAssemblyName = "Hangfire.Console"; options.FailOnUnsuccessful = false; }), "fork-console-job");
        var missing = await InvokeAsync(BuildForkCatalog(options => options.ConsoleAssemblyName = "No.Such.Console"), "fork-console-job");

        // Forcing the other console assembly reproduces the cast failure; a missing assembly leaves console calls as no-ops.
        Assert.Equal(HangfireWorkflowTestStatus.Failed, wrong.Status);
        Assert.Contains(nameof(InvalidCastException), wrong.Error);
        Assert.Equal(HangfireWorkflowTestStatus.Succeeded, missing.Status);
        Assert.Empty(missing.Progress);
    }

    [Fact]
    public void A_method_selector_can_pick_any_task_returning_method_with_the_token_first()
    {
        var operation = Assert.Single(BuildForkCatalog().Operations);

        Assert.Equal("fork-console-job", operation.Name);
        Assert.Equal(["batchSize"], operation.Parameters.Where(static parameter => !parameter.IsAmbient).Select(static parameter => parameter.Name));
    }

    [Fact]
    public void Without_a_selector_a_non_conventional_name_is_still_not_discovered()
    {
        HangfireWorkflowTestRegistrationOptions? configured = null;
        var catalog = new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(() => throw new InvalidOperationException(), [typeof(ForkConsoleJob).Assembly], [typeof(ForkJobBase<>)], options => configured = options)
            .Build();

        Assert.Empty(catalog.Operations);
        Assert.Contains(configured!.DiscoveryReports, static report => report.JobType == typeof(ForkConsoleJob) && report.Disposition == HangfireJobDiscoveryDisposition.Skipped);
    }

    [Fact]
    public void A_selected_method_with_unsupported_parameters_is_reported()
    {
        HangfireWorkflowTestRegistrationOptions? configured = null;
        var catalog = new OperationCatalogBuilder()
            .RegisterDerivedWorkflowTests(() => throw new InvalidOperationException(), [typeof(ForkConsoleJob).Assembly], [typeof(ForkJobBase<>)], options =>
            {
                options.MethodSelector = static type => type.GetMethod(nameof(ToString), Type.EmptyTypes);
                configured = options;
            })
            .Build();

        Assert.Empty(catalog.Operations);
        var report = Assert.Single(configured!.DiscoveryReports, static report => report.JobType == typeof(ForkConsoleJob));
        Assert.Equal(HangfireJobDiscoveryDisposition.Skipped, report.Disposition);
        Assert.Contains("CancellationToken", report.Reason);
    }

    [Fact]
    public async Task Enqueue_registration_passes_the_options_where_a_token_first_method_expects_them()
    {
        var client = new RecordingBackgroundJobClient();
        var catalog = new OperationCatalogBuilder()
            .RegisterAttributeJobs(client, [typeof(TokenFirstAttributeJob).Assembly], options => options.MethodSelector = static type => type == typeof(TokenFirstAttributeJob) ? type.GetMethod(nameof(TokenFirstAttributeJob.Run)) : null)
            .Build();

        var operation = catalog.Operations.Single(static operation => operation.Name.Contains("token-first", StringComparison.Ordinal));
        var invocation = await new OperationInvoker(new ServiceCollection().BuildServiceProvider(), policies: [new DangerousOperationConfirmationPolicy()]).InvokeAsync(
            operation,
            Inputs("""{"options":{"BatchSize":3}}"""),
            TestContext.Current.CancellationToken,
            OperationConfirmation.Confirmed);
        Assert.True(invocation.Succeeded, invocation.Error);

        var job = Assert.Single(client.Jobs);
        Assert.Equal(nameof(TokenFirstAttributeJob.Run), job.Method.Name);
        Assert.IsType<CancellationToken>(job.Args[0]);
        Assert.Equal(3, Assert.IsType<ForkJobOptions>(job.Args[1]).BatchSize);
    }

    [Fact]
    public async Task Recurring_job_registrations_run_in_process_with_their_preset_arguments()
    {
        var catalog = new OperationCatalogBuilder()
            .RegisterRecurringJobRuns(
                () => new ServiceCollection().BuildServiceProvider(),
                manager =>
                {
                    manager.AddOrUpdate<ForkRecurringJob>("Sync EU:Weekly", job => job.Sync("eu", 7, null, CancellationToken.None), Cron.Weekly);
                    manager.AddOrUpdate<ForkRecurringJob>("removed", job => job.Sync("us", 1, null, CancellationToken.None), Cron.Daily);
                    manager.RemoveIfExists("removed");
                })
            .Build();

        var operation = Assert.Single(catalog.Operations);
        Assert.Equal("sync-eu-weekly", operation.Name);
        Assert.Equal("Hangfire recurring jobs", operation.Category);
        Assert.DoesNotContain(operation.Parameters, static parameter => !parameter.IsAmbient);

        var result = await InvokeAsync(catalog, "sync-eu-weekly");

        Assert.Equal(HangfireWorkflowTestStatus.Succeeded, result.Status);
        Assert.Contains("Synced eu for 7 days", result.TranscriptText);
    }

    [Fact]
    public async Task A_failing_recurring_job_run_fails_the_command()
    {
        var catalog = new OperationCatalogBuilder()
            .RegisterRecurringJobRuns(
                () => new ServiceCollection().BuildServiceProvider(),
                manager => manager.AddOrUpdate<FailingRecurringJob>("failing", job => job.RunAsync(), Cron.Daily))
            .Build();

        var result = await new OperationCommandLineAdapter(catalog, new OperationInvoker(new ServiceCollection().BuildServiceProvider(), policies: [new DangerousOperationConfirmationPolicy()]))
            .ExecuteAsync(["Hangfire", "recurring", "jobs", "failing", "--confirm"], TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("recurring boom", result.Error);
    }

    public sealed class FailingRecurringJob
    {
        public Task RunAsync() => throw new InvalidOperationException("recurring boom");
    }

    [HangfireJob]
    public sealed class TokenFirstAttributeJob
    {
        public Task Run(CancellationToken cancellationToken, ForkJobOptions options) => Task.CompletedTask;
    }

    private sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        public List<Job> Jobs { get; } = [];

        public string Create(Job job, global::Hangfire.States.IState state)
        {
            Jobs.Add(job);
            return Jobs.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public bool ChangeState(string jobId, global::Hangfire.States.IState state, string expectedState) => true;
    }
}
