using Hangfire.Console;
using Hangfire.Server;
using Microsoft.Extensions.Logging;

namespace DotNetAgentSurface.Hangfire.Tests.ForkJobs;

public sealed class ForkJobOptions
{
    public int BatchSize { get; set; } = 10;
}

// Mirrors a job base whose entry point is Run(CancellationToken, TOptions?) rather than Execute/ExecuteAsync.
public abstract class ForkJobBase<TOptions>(PerformContext context, ILogger logger)
    where TOptions : class
{
    protected PerformContext Context { get; } = context;

    protected ILogger Logger { get; } = logger;

    public async Task Run(CancellationToken cancellationToken, TOptions? options)
    {
        Logger.LogInformation("Starting {Name}", GetType().Name);
        await RunCoreAsync(options, cancellationToken);
        Logger.LogInformation("Finished {Name}", GetType().Name);
    }

    protected abstract Task RunCoreAsync(TOptions? options, CancellationToken cancellationToken);
}

public sealed class ForkConsoleJob(PerformContext context, ILogger<ForkConsoleJob> logger) : ForkJobBase<ForkJobOptions>(context, logger)
{
    protected override Task RunCoreAsync(ForkJobOptions? options, CancellationToken cancellationToken)
    {
        Context.WriteLine($"batch size {options?.BatchSize}");
        Logger.LogInformation("Batch size {BatchSize}", options?.BatchSize);
        var bar = Context.WriteProgressBar("fork-import");
        bar.SetValue(50);
        bar.SetValue(100);
        return Task.CompletedTask;
    }
}

public sealed class ForkRecurringJob(ILogger<ForkRecurringJob> logger)
{
    public Task Sync(string region, int days, PerformContext? performContext, CancellationToken cancellationToken)
    {
        performContext?.WriteLine($"syncing {region}");
        logger.LogInformation("Synced {Region} for {Days} days", region, days);
        return Task.CompletedTask;
    }
}
