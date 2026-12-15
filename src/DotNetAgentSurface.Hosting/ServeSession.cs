using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hosting;

/// <summary>The state shared by every call of one resident run: the lazy root, the invoker and the call gate.</summary>
internal sealed class ServeSession(
    AgentSurfaceCliContext context,
    AgentSurfaceCliHostOptions options,
    IServiceProvider services,
    OperationInvoker invoker,
    ServeSnapshot? snapshot = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal ValueTask<OperationInvocationResult> InvokeAsync(
        OperationDescriptor operation,
        IReadOnlyDictionary<string, JsonElement> inputs,
        OperationConfirmation confirmation,
        string? requestCredential,
        CancellationToken cancellationToken) =>
        RunAsync(
            AgentSurface.Cli,
            Guid.NewGuid().ToString("N"),
            requestCredential,
            (invocation, token) => invoker.InvokeAsync(operation, inputs, token, confirmation, invocation),
            cancellationToken);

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
