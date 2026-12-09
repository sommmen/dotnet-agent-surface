using DotNetAgentSurface.Cap;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the publisher-only CAP runtime.</summary>
public static class CapPublisherServiceCollectionExtensions
{
    /// <summary>
    /// Adds a publisher-only CAP runtime for hosts whose CAP bootstrapper never runs, such as a CLI. The first publish
    /// starts CAP's dispatcher (never the consumers or the retry processors), so a message is sent while the process
    /// lives instead of waiting for another instance's retry processor. Every invocation reports the messages it
    /// published in <see cref="OperationInvocationResult.SideEffects"/> under <c>events</c>
    /// (<see cref="CapPublishEvents"/>), and <see cref="ICapPublishOutcomeTracker"/> exposes their outcomes.
    /// When the host is disposed, in-flight sends get at most <see cref="CapPublisherRuntimeOptions.FlushTimeout"/>.
    /// </summary>
    /// <param name="services">The service collection, on which <c>AddCap</c> has already been called.</param>
    /// <param name="configure">Configures the runtime.</param>
    /// <exception cref="InvalidOperationException"><c>AddCap</c> has not been called.</exception>
    public static IServiceCollection AddAgentSurfaceCapPublisher(this IServiceCollection services, Action<CapPublisherRuntimeOptions>? configure = null)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        services.AddOptions<CapPublisherRuntimeOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(CapPublishOutcomeTracker)))
        {
            return services;
        }

        var dispatcher = Find<IDispatcher>(services);
        var sender = Find<IMessageSender>(services);
        var publisher = Find<ICapPublisher>(services);

        services.AddSingleton<CapPublishOutcomeTracker>();
        services.AddSingleton<ICapPublishOutcomeTracker>(static provider => provider.GetRequiredService<CapPublishOutcomeTracker>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationInvocationFilter, CapPublishEventsFilter>());

        Replace(services, dispatcher, provider => new PublisherOnlyDispatcher(
            (IDispatcher)Create(provider, dispatcher),
            provider.GetRequiredService<CapPublishOutcomeTracker>(),
            provider.GetRequiredService<IDataStorage>()));
        Replace(services, sender, provider => new TrackingMessageSender(
            (IMessageSender)Create(provider, sender),
            provider.GetRequiredService<CapPublishOutcomeTracker>()));
        Replace(services, publisher, provider => new TrackingCapPublisher(
            new StorageInitializingCapPublisher((ICapPublisher)Create(provider, publisher)),
            provider.GetRequiredService<CapPublishOutcomeTracker>()));
        return services;
    }

    private static ServiceDescriptor Find<TService>(IServiceCollection services) =>
        services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(TService) && !descriptor.IsKeyedService)
        ?? throw new InvalidOperationException(
            $"{typeof(TService).Name} is not registered; call services.AddCap(...) before services.AddAgentSurfaceCapPublisher().");

    private static void Replace(IServiceCollection services, ServiceDescriptor original, Func<IServiceProvider, object> factory)
    {
        services.Remove(original);
        services.Add(ServiceDescriptor.Describe(original.ServiceType, factory, original.Lifetime));
    }

    private static object Create(IServiceProvider provider, ServiceDescriptor descriptor) =>
        descriptor.ImplementationInstance
        ?? descriptor.ImplementationFactory?.Invoke(provider)
        ?? (descriptor.ImplementationType is { } type
            ? ActivatorUtilities.CreateInstance(provider, type)
            : throw new InvalidOperationException($"Cannot decorate the {descriptor.ServiceType.Name} registration."));
}

internal sealed class StorageInitializingCapPublisher(ICapPublisher inner) : ICapPublisher
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _initialized;

    public IServiceProvider ServiceProvider => inner.ServiceProvider;

    public ICapTransaction? Transaction
    {
        get => inner.Transaction;
        set => inner.Transaction = value;
    }

    public async Task PublishAsync<T>(string name, T? contentObj, string? callbackName = null, CancellationToken cancellationToken = default)
    {
        await EnsureStorageAsync(cancellationToken).ConfigureAwait(false);
        await inner.PublishAsync(name, contentObj, callbackName, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishAsync<T>(string name, T? contentObj, IDictionary<string, string?> headers, CancellationToken cancellationToken = default)
    {
        await EnsureStorageAsync(cancellationToken).ConfigureAwait(false);
        await inner.PublishAsync(name, contentObj, headers, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishDelayAsync<T>(TimeSpan delayTime, string name, T? contentObj, string? callbackName = null, CancellationToken cancellationToken = default)
    {
        await EnsureStorageAsync(cancellationToken).ConfigureAwait(false);
        await inner.PublishDelayAsync(delayTime, name, contentObj, callbackName, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishDelayAsync<T>(TimeSpan delayTime, string name, T? contentObj, IDictionary<string, string?> headers, CancellationToken cancellationToken = default)
    {
        await EnsureStorageAsync(cancellationToken).ConfigureAwait(false);
        await inner.PublishDelayAsync(delayTime, name, contentObj, headers, cancellationToken).ConfigureAwait(false);
    }

    public void Publish<T>(string name, T? contentObj, string? callbackName = null) =>
        PublishAsync(name, contentObj, callbackName).ConfigureAwait(false).GetAwaiter().GetResult();

    public void Publish<T>(string name, T? contentObj, IDictionary<string, string?> headers) =>
        PublishAsync(name, contentObj, headers).ConfigureAwait(false).GetAwaiter().GetResult();

    public void PublishDelay<T>(TimeSpan delayTime, string name, T? contentObj, IDictionary<string, string?> headers) =>
        PublishDelayAsync(delayTime, name, contentObj, headers).ConfigureAwait(false).GetAwaiter().GetResult();

    public void PublishDelay<T>(TimeSpan delayTime, string name, T? contentObj, string? callbackName = null) =>
        PublishDelayAsync(delayTime, name, contentObj, callbackName).ConfigureAwait(false).GetAwaiter().GetResult();

    // CAP's bootstrapper creates the tables; without it the first outbox insert would hit a missing table. The
    // initializers are idempotent, so a bootstrapper starting in the same process or another instance is harmless.
    private async Task EnsureStorageAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            try
            {
                await inner.ServiceProvider.GetRequiredService<IStorageInitializer>().InitializeAsync(cancellationToken).ConfigureAwait(false);
                _initialized = true;
            }
            catch (Exception exception) when (exception is not (InvalidOperationException or OperationCanceledException or OutOfMemoryException))
            {
            }
        }
        finally
        {
            _lock.Release();
        }
    }
}
