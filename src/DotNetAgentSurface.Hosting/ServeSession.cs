using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hosting;

/// <summary>The state shared by every call of one resident run: the lazy root, the invoker and the call gate.</summary>
internal sealed class ServeSession(
    AgentSurfaceCliContext context,
    AgentSurfaceCliHostOptions options,
    IServiceProvider services,
    ServeSnapshot? snapshot = null) : IOperationSession, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<object, IAsyncDisposable> _state = [];
    private bool _disposed;

    /// <summary>Returns the state stored under <paramref name="key"/> for this session, creating it on first use.</summary>
    public T GetOrAdd<T>(object key, Func<T> factory)
        where T : class, IAsyncDisposable
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_state.TryGetValue(key, out var existing))
            {
                existing = factory();
                _state[key] = existing;
            }

            return (T)existing;
        }
    }

    /// <summary>Disposes the session state, newest first. A failure in one item does not stop the others from being disposed.</summary>
    public async ValueTask DisposeAsync()
    {
        IAsyncDisposable[] items;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            items = [.. _state.Values];
            _state.Clear();
        }

        foreach (var item in items.Reverse())
        {
            try
            {
                await item.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="run"/> as one guarded call: serialised by the call gate, refused when the build output changed, in its
    /// own service scope and with the per-call credential set on the accessor, which is cleared again before the gate is released.
    /// </summary>
    internal async ValueTask<T> RunAsync<T>(
        AgentSurface surface,
        string requestId,
        string? requestCredential,
        Func<OperationInvocationContext, CancellationToken, ValueTask<T>> run,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureFresh();
            var scopeFactory = services.GetService(typeof(IServiceScopeFactory)) as IServiceScopeFactory
                ?? throw new AgentSurfaceConfigurationException("The service provider must support scopes.");
            await using var scope = scopeFactory.CreateAsyncScope();

            string? credential = null;
            if (options.Credential is { } credentialOptions)
            {
                credential = NonEmpty(requestCredential) ?? NonEmpty(AgentSurfaceCliHost.ReadCredentialEnvironment(credentialOptions));
                if (credential is null && credentialOptions.Resolver is { } resolver)
                {
                    credential = await resolver(new AgentSurfaceCliCredentialContext(scope.ServiceProvider, context.Flags, context.Environment), cancellationToken).ConfigureAwait(false);
                }

                if (credentialOptions.Accessor is { } accessor)
                {
                    accessor.Credential = credential;
                }
            }

            var invocation = new OperationInvocationContext(Credential: NonEmpty(credential))
            {
                Surface = surface,
                RequestId = requestId,
                Services = scope.ServiceProvider,
                Session = this,
            };
            return await run(invocation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (options.Credential?.Accessor is { } accessor)
            {
                accessor.Credential = null;
            }

            _gate.Release();
        }
    }
    private void EnsureFresh()
    {
        if (snapshot?.Check() is not { State: not ServeSnapshotState.Fresh } check)
        {
            return;
        }

        throw new ServeStaleBuildException(check.State == ServeSnapshotState.Unavailable
            ? $"Build output is not readable: {check.Detail}. Prepare a new snapshot and restart this serve session."
            : "Build output changed. Prepare a new snapshot and restart this serve session.");
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

internal sealed class ServeStaleBuildException(string message) : Exception(message);
