using System.Text.Json;
using System.Security.Claims;

namespace DotNetAgentSurface.Core;

/// <summary>Determines whether an operation may be invoked for a particular request.</summary>
public interface IOperationInvocationPolicy
{
    ValueTask<OperationPolicyResult> EvaluateAsync(
        OperationDescriptor operation,
        IReadOnlyDictionary<string, JsonElement>? inputs,
        OperationConfirmation? confirmation = null,
        CancellationToken cancellationToken = default,
        OperationInvocationContext? invocationContext = null);
}

/// <summary>
/// Marker implemented by policies that actually enforce <see cref="AgentSafetyLevel.Confirm"/>/
/// <see cref="AgentSafetyLevel.Dangerous"/> confirmation semantics (for example, <see
/// cref="DangerousOperationConfirmationPolicy"/>).
/// </summary>
/// <remarks>
/// <see cref="AgentOperationAttribute.SafetyLevel"/>/<see cref="OperationDescriptor.SafetyLevel"/> is metadata
/// only — it is not, by itself, enforced. <see cref="OperationInvoker"/> uses this marker to detect the common
/// trap where an operation's safety level looks gated (<c>Confirm</c> or <c>Dangerous</c>) but no supplied policy
/// actually implements confirmation enforcement, which would otherwise let unconfirmed invocations silently
/// succeed. Implement this interface on a custom policy if it enforces confirmation the same way <see
/// cref="DangerousOperationConfirmationPolicy"/> does, so <see cref="OperationInvoker"/> recognizes it.
/// </remarks>
public interface IConfirmationEnforcingPolicy : IOperationInvocationPolicy
{
}

/// <summary>
/// Trusted, host-supplied caller information for an operation invocation.
/// </summary>
/// <remarks>
/// This value must be created by the host after authentication. It is deliberately separate from operation inputs;
/// callers cannot inject an identity through the JSON argument object.
/// </remarks>
public sealed record OperationInvocationContext(ClaimsPrincipal? Principal = null, string? Credential = null)
{
    public static OperationInvocationContext Empty { get; } = new();

    /// <summary>The adapter surface performing the invocation. Adapters set this on the context they pass to the invoker.</summary>
    public AgentSurface Surface { get; init; }

    /// <summary>An optional host-supplied correlation identifier for the request, for logging and tracing.</summary>
    public string? RequestId { get; init; }

    /// <summary>The output format the caller asked for (for example <c>json</c> or <c>toon</c>), or <see langword="null"/> when none was requested. Adapters that have no such flag leave it unset.</summary>
    public string? OutputFormat { get; init; }

    /// <summary>
    /// Gets whether the caller asked operations that wrap an HTTP exchange to include the response headers in their result.
    /// The command-line adapter sets it from <c>--headers</c>.
    /// </summary>
    public bool IncludeResponseHeaders { get; init; }

    /// <summary>
    /// Gets the request-scoped service provider. When set, it resolves operation targets and ambient parameters instead of
    /// the invoker's root provider, so scoped services work.
    /// </summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>
    /// Gets the state that outlives a single call, or <see langword="null"/> when the host runs each call on its own (the one-shot
    /// command line, an MCP or HTTP host). Only a resident host such as <c>AgentSurfaceCliHost.ServeAsync</c> provides one.
    /// </summary>
    public IOperationSession? Session { get; init; }

    public bool HasAuthenticatedPrincipal => Principal?.Identity?.IsAuthenticated == true;
}

/// <summary>
/// State shared by every call of one resident host run. A resident host disposes it when it stops, whether that is an exit request,
/// end of input, an idle timeout or cancellation.
/// </summary>
public interface IOperationSession
{
    /// <summary>Returns the state stored under <paramref name="key"/>, creating it with <paramref name="factory"/> on first use.</summary>
    /// <typeparam name="T">The state type. It is disposed asynchronously when the session ends.</typeparam>
    /// <param name="key">Identifies the state; use a type or an object nobody else can create.</param>
    /// <param name="factory">Creates the state. It runs at most once per key.</param>
    T GetOrAdd<T>(object key, Func<T> factory)
        where T : class, IAsyncDisposable;
}

/// <summary>Explicit, host-supplied approval for safety-gated operation invocations.</summary>
public sealed record OperationConfirmation(bool IsConfirmed, bool IsDangerousConfirmed)
{
    public static OperationConfirmation None { get; } = new(false, false);

    public static OperationConfirmation Confirmed { get; } = new(true, false);

    public static OperationConfirmation DangerousConfirmed { get; } = new(true, true);
}

public sealed record OperationPolicyResult(bool IsAllowed, string? Error)
{
    public static OperationPolicyResult Allow() => new(true, null);

    public static OperationPolicyResult Deny(string error)
    {
        Guard.ThrowIfNullOrWhiteSpace(error);
        return new(false, error);
    }
}

/// <summary>Requires explicit host approval for <see cref="AgentSafetyLevel.Confirm"/> and dangerous operations.</summary>
public sealed class DangerousOperationConfirmationPolicy : IConfirmationEnforcingPolicy
{
    private readonly Func<OperationDescriptor, IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<bool>>? _isConfirmed;

    /// <summary>Creates a fail-closed policy that accepts only explicit host confirmation metadata.</summary>
    public DangerousOperationConfirmationPolicy()
    {
    }

    /// <summary>
    /// Creates a policy with a host approval callback. The callback is retained for compatibility; hosts should prefer
    /// passing <see cref="OperationConfirmation"/> to the invocation because it makes non-interactive approval explicit.
    /// </summary>
    public DangerousOperationConfirmationPolicy(
        Func<OperationDescriptor, IReadOnlyDictionary<string, JsonElement>?, CancellationToken, ValueTask<bool>> isConfirmed)
    {
        _isConfirmed = isConfirmed ?? throw new ArgumentNullException(nameof(isConfirmed));
    }

    public async ValueTask<OperationPolicyResult> EvaluateAsync(
        OperationDescriptor operation,
        IReadOnlyDictionary<string, JsonElement>? inputs,
        OperationConfirmation? confirmation = null,
        CancellationToken cancellationToken = default,
        OperationInvocationContext? invocationContext = null)
    {
        Guard.ThrowIfNull(operation);

        var isAllowed = operation.SafetyLevel switch
        {
            AgentSafetyLevel.Safe => true,
            AgentSafetyLevel.Confirm => confirmation?.IsConfirmed == true,
            AgentSafetyLevel.Dangerous => confirmation?.IsDangerousConfirmed == true,
            _ => false,
        };

        if (isAllowed)
        {
            return OperationPolicyResult.Allow();
        }

        if (_isConfirmed is not null && await _isConfirmed(operation, inputs, cancellationToken).ConfigureAwait(false))
        {
            return OperationPolicyResult.Allow();
        }

        return OperationPolicyResult.Deny($"Operation '{operation.Name}' requires explicit confirmation.");
    }
}
