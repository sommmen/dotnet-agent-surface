using Hangfire.Console;
using Hangfire.Server;
using Microsoft.Extensions.Logging;

// Reproduces the shape of a production job hierarchy that implements its own interfaces and never references this
// library: public ExecuteAsync entry points plus protected abstract overloads that subclasses implement.
namespace DotNetAgentSurface.Hangfire.Tests.Unit;

public interface IShopJob
{
    Task ExecuteAsync(CancellationToken cancellationToken);
}

public interface IShopJob<TOptions>
{
    Task ExecuteAsync(TOptions options, CancellationToken cancellationToken);
}

public sealed class ShopJobContext(PerformContext context, ILogger logger)
{
    public ILogger Logger { get; } = logger;

    public PerformContext Performance { get; } = context;

    public void WriteLine(string message)
    {
        Performance.WriteLine(message);
        Performance.WriteProgressBar("progress").SetValue(100);
        Logger.LogInformation("{Message}", message);
    }
}

public abstract class ShopJobBase<TSelf> : IShopJob
    where TSelf : ShopJobBase<TSelf>
{
    private readonly PerformContext _context;
    private readonly ILogger<TSelf> _logger;

    protected ShopJobBase(PerformContext context, ILogger<TSelf> logger)
    {
        _context = context;
        _logger = logger;
    }

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting background job {Name}", GetType().Name);
        await ExecuteAsync(new ShopJobContext(_context, _logger), cancellationToken);
        _logger.LogInformation("Finished background job {Name}", GetType().Name);
    }

    protected abstract Task ExecuteAsync(ShopJobContext context, CancellationToken cancellationToken);
}

public abstract class ShopJobBase<TOptions, TSelf> : IShopJob<TOptions>
    where TSelf : ShopJobBase<TOptions, TSelf>
{
    private readonly PerformContext _context;
    private readonly ILogger<TSelf> _logger;

    protected ShopJobBase(PerformContext context, ILogger<TSelf> logger)
    {
        _context = context;
        _logger = logger;
    }

    public async Task ExecuteAsync(TOptions options, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting background job {Name}", GetType().Name);
        await ExecuteAsync(options, new ShopJobContext(_context, _logger), cancellationToken);
        _logger.LogInformation("Finished background job {Name}", GetType().Name);
    }

    protected abstract Task ExecuteAsync(TOptions options, ShopJobContext context, CancellationToken cancellationToken);
}

public sealed class ScopedRepository : IDisposable
{
    private static int _created;
    private static int _disposed;

    public ScopedRepository() => Interlocked.Increment(ref _created);

    public static int Created => _created;

    public static int Disposed => _disposed;

    public static void Reset()
    {
        _created = 0;
        _disposed = 0;
    }

    public void Dispose() => Interlocked.Increment(ref _disposed);
}

public sealed class IndexProductsJob(PerformContext context, ILogger<IndexProductsJob> logger, ScopedRepository repository)
    : ShopJobBase<IndexProductsJob>(context, logger)
{
    protected override Task ExecuteAsync(ShopJobContext context, CancellationToken cancellationToken)
    {
        context.WriteLine($"Indexed products with repository {repository.GetHashCode()}");
        return Task.CompletedTask;
    }
}

public sealed record IndexStoreProductOptions(Guid StoreId, bool DryRun = true);

public sealed class IndexStoreProductsJob(PerformContext context, ILogger<IndexStoreProductsJob> logger)
    : ShopJobBase<IndexStoreProductOptions, IndexStoreProductsJob>(context, logger)
{
    protected override Task ExecuteAsync(IndexStoreProductOptions options, ShopJobContext context, CancellationToken cancellationToken)
    {
        context.WriteLine($"store {options.StoreId} dryRun {options.DryRun}");
        return Task.CompletedTask;
    }
}

public sealed class RecalculateCostsOptions
{
    public bool DryRun { get; set; } = true;
}

public sealed class RecalculateCostsJob(PerformContext context, ILogger<RecalculateCostsJob> logger)
    : ShopJobBase<RecalculateCostsOptions, RecalculateCostsJob>(context, logger)
{
    protected override Task ExecuteAsync(RecalculateCostsOptions options, ShopJobContext context, CancellationToken cancellationToken)
    {
        context.WriteLine($"dryRun {options.DryRun}");
        return Task.CompletedTask;
    }
}

public sealed class FailingShopJob(PerformContext context, ILogger<FailingShopJob> logger)
    : ShopJobBase<FailingShopJob>(context, logger)
{
    protected override Task ExecuteAsync(ShopJobContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("store is closed");
}

public sealed class ScalarOptionsJob(PerformContext context, ILogger<ScalarOptionsJob> logger)
    : ShopJobBase<Guid, ScalarOptionsJob>(context, logger)
{
    protected override Task ExecuteAsync(Guid options, ShopJobContext context, CancellationToken cancellationToken)
    {
        context.WriteLine($"scalar {options}");
        return Task.CompletedTask;
    }
}

public abstract class IntermediateJobBase<TSelf>(PerformContext context, ILogger<TSelf> logger) : ShopJobBase<TSelf>(context, logger)
    where TSelf : IntermediateJobBase<TSelf>;

public sealed class IntermediateDerivedJob(PerformContext context, ILogger<IntermediateDerivedJob> logger)
    : IntermediateJobBase<IntermediateDerivedJob>(context, logger)
{
    protected override Task ExecuteAsync(ShopJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class ProgressOnlyJob(PerformContext context, ILogger<ProgressOnlyJob> logger)
    : ShopJobBase<ProgressOnlyJob>(context, logger)
{
    protected override Task ExecuteAsync(ShopJobContext context, CancellationToken cancellationToken)
    {
        var import = context.Performance.WriteProgressBar("import");
        import.SetValue(25);
        import.SetValue(60);
        import.SetValue(100);
        context.Performance.WriteProgressBar(0).SetValue(50);
        return Task.CompletedTask;
    }
}

public sealed class FailingProgressJob(PerformContext context, ILogger<FailingProgressJob> logger)
    : ShopJobBase<FailingProgressJob>(context, logger)
{
    protected override Task ExecuteAsync(ShopJobContext context, CancellationToken cancellationToken)
    {
        context.Performance.WriteLine("console only line");
        context.Performance.WriteProgressBar("export", 0).SetValue(40);
        throw new InvalidOperationException("export interrupted");
    }
}
