using System.Text.Json;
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

    /// <summary>
    /// Gets or sets whether a resident host (<c>AgentSurfaceCliHost.ServeAsync</c>) keeps one connection to this hub open for the whole
    /// session instead of opening and closing one per call, so connection-scoped hub state such as group membership and
    /// <c>Context.ConnectionId</c> carries from one call to the next. Defaults to <see langword="false"/>, and a host without a session
    /// (the one-shot command line, MCP or HTTP hosts) always uses one connection per call. The connection is replaced when it is no
    /// longer connected, when a call fails because the connection broke, or when the endpoint or credential changes; it is closed
    /// when the session ends. Caller events are captured only while a call runs, and the hub's automatic reconnect is never used.
    /// </summary>
    public bool ReuseConnectionInSession { get; set; }

    /// <summary>
    /// Gets or sets whether a connection opened with a per-call credential (the credential the host resolved for the call) may be
    /// reused. Defaults to <see langword="false"/>: a call that carries a credential then gets its own connection, closed when the
    /// call ends, so no credential outlives its call. When <see langword="true"/> the connection stays authenticated as that credential
    /// for the session, is reused only by calls that carry the same credential, and is replaced when the credential changes.
    /// Only meaningful with <see cref="ReuseConnectionInSession"/>.
    /// </summary>
    public bool KeepCredentialedConnection { get; set; }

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
    private static readonly JsonSerializerOptions EventJson = new(JsonSerializerDefaults.Web);

    private readonly List<(string Name, int ArgumentCount, Func<JsonElement[], JsonElement[]?>? Project)> _callerEvents = [];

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

    internal IReadOnlyList<(string Name, int ArgumentCount, Func<JsonElement[], JsonElement[]?>? Project)> CallerEvents => _callerEvents;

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
        _callerEvents.Add((eventName, argumentCount, null));
    }

    /// <summary>
    /// Captures a caller event whose single argument is read as <typeparamref name="T"/>, so only the members of
    /// <typeparamref name="T"/> reach the result and anything else the hub sent is dropped. Use a narrow type to expose a
    /// callback-style hub method without leaking the raw payload. The captured event carries one argument: <typeparamref name="T"/>
    /// serialized with web defaults (camel-case). An event that cannot be read as <typeparamref name="T"/> is not captured.
    /// </summary>
    /// <typeparam name="T">The shape to keep.</typeparam>
    /// <param name="eventName">The client method name.</param>
    public void CaptureCallerEvent<T>(string eventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        _callerEvents.Add((eventName, 1, arguments =>
            [JsonSerializer.SerializeToElement(arguments[0].Deserialize<T>(EventJson), EventJson)]));
    }

    /// <summary>
    /// Captures a caller event through a projection, for example to redact or reshape the payload. The projection receives the
    /// raw arguments and returns the value to keep, which is serialized with web defaults into the single argument of the
    /// captured event; return <see langword="null"/> to drop the event. An event whose projection throws is not captured, so
    /// a projection never fails the call.
    /// </summary>
    /// <param name="eventName">The client method name.</param>
    /// <param name="argumentCount">The number of arguments the hub sends with it.</param>
    /// <param name="project">Maps the raw arguments to the value to keep.</param>
    public void CaptureCallerEvent(string eventName, int argumentCount, Func<JsonElement[], object?> project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentOutOfRangeException.ThrowIfNegative(argumentCount);
        ArgumentNullException.ThrowIfNull(project);
        _callerEvents.Add((eventName, argumentCount, arguments =>
            project(arguments) is { } projected ? [JsonSerializer.SerializeToElement(projected, EventJson)] : null));
    }
}

/// <summary>Configures one registered hub stream operation.</summary>
public sealed class SignalRClientStreamOptions : SignalRClientMethodOptions
{
    /// <summary>Gets or sets how many items are collected before the stream is cancelled. Defaults to 100.</summary>
    public int MaxItems { get; set; } = 100;
}


