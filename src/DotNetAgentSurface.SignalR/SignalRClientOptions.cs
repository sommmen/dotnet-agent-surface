using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http.Connections.Client;

namespace DotNetAgentSurface.SignalR;

/// <summary>
/// Configures how a named hub is reached. The endpoint and credentials are fixed by the host here and can never be
/// supplied or overridden by an operation caller.
/// </summary>
public sealed class SignalRClientHubOptions
{
    /// <summary>
    /// Gets or sets a callback that configures the connection, normally to attach the host's own credentials through
    /// <see cref="HttpConnectionOptions.AccessTokenProvider"/>. It runs for every call after the library's defaults, so
    /// it can also override them. The library never forges identities; the hub's real authentication pipeline decides.
    /// </summary>
    public Action<HttpConnectionOptions, IServiceProvider>? ConfigureConnection { get; set; }

    /// <summary>
    /// Gets or sets whether the hub may live on a non-loopback host. Defaults to <see langword="false"/>, which
    /// restricts the hub to <c>localhost</c> or a loopback address. A non-loopback hub must also use <c>https</c>.
    /// </summary>
    public bool AllowNonLoopbackEndpoint { get; set; }

    /// <summary>Gets or sets the category assigned to the hub's operations. Defaults to <c>SignalR</c>.</summary>
    public string? Category { get; set; } = "SignalR";

    /// <summary>Gets or sets the default safety level of the hub's operations. A hub method may change state, so it defaults to <see cref="AgentSafetyLevel.Confirm"/>.</summary>
    public AgentSafetyLevel SafetyLevel { get; set; } = AgentSafetyLevel.Confirm;

    /// <summary>Gets or sets the default time a call may take, including connecting. Defaults to 30 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Configures one registered hub method operation.</summary>
public class SignalRClientMethodOptions
{
    private readonly List<(string Name, int ArgumentCount)> _callerEvents = [];

    /// <summary>Gets or sets the operation name. Defaults to <c>signalr-{hub}-{method}</c> in kebab-case.</summary>
    public string? OperationName { get; set; }

    /// <summary>Gets or sets the operation description. A default naming the hub and method is used when empty.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the safety level. Defaults to the hub's <see cref="SignalRClientHubOptions.SafetyLevel"/>.</summary>
    public AgentSafetyLevel? SafetyLevel { get; set; }

    /// <summary>Gets or sets the time limit. Defaults to the hub's <see cref="SignalRClientHubOptions.Timeout"/>.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Gets or sets a hook for the remaining registration metadata, such as examples or invocation policies.</summary>
    public Action<OperationRegistrationOptions>? ConfigureOperation { get; set; }

    internal IReadOnlyList<(string Name, int ArgumentCount)> CallerEvents => _callerEvents;

    /// <summary>Gets or sets how many caller events are kept before further ones are dropped. Defaults to 100.</summary>
    public int MaxCapturedEvents { get; set; } = 100;

    /// <summary>
    /// Captures a client method the hub invokes on the calling connection while the call runs, for example
    /// <c>Clients.Caller.SendAsync("Progress", ...)</c>. Only listed events are captured; all others are ignored.
    /// </summary>
    /// <param name="eventName">The client method name.</param>
    /// <param name="argumentCount">The number of arguments the hub sends with it. Defaults to 1.</param>
    public void CaptureCallerEvent(string eventName, int argumentCount = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentOutOfRangeException.ThrowIfNegative(argumentCount);
        _callerEvents.Add((eventName, argumentCount));
    }
}

/// <summary>Configures one registered hub stream operation.</summary>
public sealed class SignalRClientStreamOptions : SignalRClientMethodOptions
{
    /// <summary>Gets or sets how many items are collected before the stream is cancelled. Defaults to 100.</summary>
    public int MaxItems { get; set; } = 100;
}

