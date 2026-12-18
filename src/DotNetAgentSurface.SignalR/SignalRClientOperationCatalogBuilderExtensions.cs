using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.SignalR;

/// <summary>
/// Registers operations that call explicitly allowed methods on named SignalR hubs through a real client connection.
/// </summary>
public static class SignalRClientOperationCatalogBuilderExtensions
{
    /// <summary>
    /// Adds an opt-in set of client-to-server operations for one hub. Each call opens a new connection to
    /// <paramref name="url"/> (unless <see cref="SignalRClientHubOptions.ReuseConnectionInSession"/> is set and a resident host provides a session), so the hub's real authentication, authorization, filters and connection lifetime
    /// (<c>OnConnectedAsync</c> / <c>OnDisconnectedAsync</c>) all run exactly as for any other client, and the
    /// connection is closed when the call ends. Only methods registered on the <see cref="SignalRClientHubBuilder"/> can be
    /// called; the hub, endpoint, method and credentials are never taken from the operation caller.
    /// </summary>
    /// <param name="builder">The catalog builder.</param>
    /// <param name="hubName">A short name for the hub (letters, digits, <c>-</c>, <c>_</c>, <c>.</c>); it becomes part of each operation name.</param>
    /// <param name="url">The hub endpoint. Must be a loopback address unless <see cref="SignalRClientHubOptions.AllowNonLoopbackEndpoint"/> is set, in which case it must use https.</param>
    /// <param name="configure">Registers the callable methods and the hub options.</param>
    /// <exception cref="AgentSurfaceConfigurationException">
    /// Thrown while registering (not when an operation runs) when the hub name or URL is invalid, for example a non-loopback
    /// URL without <see cref="SignalRClientHubOptions.AllowNonLoopbackEndpoint"/>, or when no method was registered. It derives
    /// from <see cref="ArgumentException"/>, and <c>AgentSurfaceCliHost</c> reports it as a one-line usage error (exit code 2).
    /// Use the <see cref="Func{IServiceProvider, Uri}"/> overload to defer URL validation until an operation runs.
    /// </exception>
    public static OperationCatalogBuilder AddSignalRClientHub(
        this OperationCatalogBuilder builder,
        string hubName,
        Uri url,
        Action<SignalRClientHubBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(url);

        var hub = new SignalRClientHubBuilder(hubName, url, null);
        configure(hub);
        hub.Apply(builder);
        return builder;
    }
    /// <summary>
    /// Adds the same opt-in operations as the <see cref="Uri"/> overload, but resolves the hub endpoint from the service provider
    /// each time an operation runs, so registering needs no configuration and a missing or unsafe endpoint is reported as an
    /// <see cref="AgentSurfaceConfigurationException"/> (a usage error) by the operation that needs it, never while
    /// building the catalog. The resolved URL is validated exactly like a fixed one.
    /// </summary>
    /// <param name="builder">The catalog builder.</param>
    /// <param name="hubName">A short name for the hub (letters, digits, <c>-</c>, <c>_</c>, <c>.</c>); it becomes part of each operation name.</param>
    /// <param name="urlFactory">Returns the hub endpoint. The provider is the one passed to the invocation.</param>
    /// <param name="configure">Registers the callable methods and the hub options.</param>
    public static OperationCatalogBuilder AddSignalRClientHub(
        this OperationCatalogBuilder builder,
        string hubName,
        Func<IServiceProvider, Uri> urlFactory,
        Action<SignalRClientHubBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(urlFactory);

        var hub = new SignalRClientHubBuilder(hubName, null, urlFactory);
        configure(hub);
        hub.Apply(builder);
        return builder;
    }
}

/// <summary>Collects the hub methods a consumer opts in to.</summary>
public sealed class SignalRClientHubBuilder
{
    private readonly string _hubName;
    private readonly Uri? _url;
    private readonly Func<IServiceProvider, Uri>? _urlFactory;
    private readonly List<Action<OperationCatalogBuilder, SignalRClientHubOptions>> _registrations = [];

    internal SignalRClientHubBuilder(string hubName, Uri? url, Func<IServiceProvider, Uri>? urlFactory)
    {
        if (string.IsNullOrWhiteSpace(hubName))
        {
            throw new AgentSurfaceConfigurationException("A hub name is required.");
        }

        foreach (var character in hubName)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.'))
            {
                throw new AgentSurfaceConfigurationException("A hub name may contain only letters, digits, '-', '_' and '.'.");
            }
        }

        _hubName = hubName;
        _url = url;
        _urlFactory = urlFactory;
    }

    /// <summary>Gets the hub options. They apply to every registered method regardless of registration order.</summary>
    public SignalRClientHubOptions Options { get; } = new();

    /// <summary>Allows the hub method <paramref name="method"/>, called with one argument and returning a value.</summary>
    /// <remarks>Use <see cref="object"/> as <typeparamref name="TResult"/> for a hub method that returns nothing.</remarks>
    public SignalRClientHubBuilder Invoke<TRequest, TResult>(string method, Action<SignalRClientMethodOptions>? configure = null)
    {
        var methodOptions = Prepare(method, configure, out var operationName);
        _registrations.Add((catalog, hubOptions) =>
        {
            var target = CreateTarget(hubOptions);
            catalog.Add(
                operationName,
                Describe(methodOptions, "Calls", method),
                async (TRequest request, IServiceProvider services, OperationInvocationContext invocation, CancellationToken cancellationToken) =>
                    await SignalRClientRunner.InvokeAsync<TResult>(target, method, [request], methodOptions, services, invocation, cancellationToken).ConfigureAwait(false),
                registration => Configure(registration, hubOptions, methodOptions));
        });
        return this;
    }

    /// <summary>Allows the hub method <paramref name="method"/>, called without arguments and returning a value.</summary>
    /// <remarks>Use <see cref="object"/> as <typeparamref name="TResult"/> for a hub method that returns nothing.</remarks>
    public SignalRClientHubBuilder Invoke<TResult>(string method, Action<SignalRClientMethodOptions>? configure = null)
    {
        var methodOptions = Prepare(method, configure, out var operationName);
        _registrations.Add((catalog, hubOptions) =>
        {
            var target = CreateTarget(hubOptions);
            catalog.Add(
                operationName,
                Describe(methodOptions, "Calls", method),
                async (IServiceProvider services, OperationInvocationContext invocation, CancellationToken cancellationToken) =>
                    await SignalRClientRunner.InvokeAsync<TResult>(target, method, [], methodOptions, services, invocation, cancellationToken).ConfigureAwait(false),
                registration => Configure(registration, hubOptions, methodOptions));
        });
        return this;
    }

    /// <summary>
    /// Allows the hub streaming method <paramref name="method"/>, called with one argument. The stream is collected
    /// until it completes, <see cref="SignalRClientStreamOptions.MaxItems"/> items arrive, or the time limit elapses; the
    /// stream is then cancelled and the connection closed.
    /// </summary>
    public SignalRClientHubBuilder Stream<TRequest, TItem>(string method, Action<SignalRClientStreamOptions>? configure = null)
    {
        var methodOptions = PrepareStream(method, configure, out var operationName);
        _registrations.Add((catalog, hubOptions) =>
        {
            var target = CreateTarget(hubOptions);
            catalog.Add(
                operationName,
                Describe(methodOptions, "Collects the stream of", method),
                async (TRequest request, IServiceProvider services, OperationInvocationContext invocation, CancellationToken cancellationToken) =>
                    await SignalRClientRunner.StreamAsync<TItem>(target, method, [request], methodOptions, services, invocation, cancellationToken).ConfigureAwait(false),
                registration => Configure(registration, hubOptions, methodOptions));
        });
        return this;
    }

    /// <summary>Allows the hub streaming method <paramref name="method"/>, called without arguments.</summary>
    public SignalRClientHubBuilder Stream<TItem>(string method, Action<SignalRClientStreamOptions>? configure = null)
    {
        var methodOptions = PrepareStream(method, configure, out var operationName);
        _registrations.Add((catalog, hubOptions) =>
        {
            var target = CreateTarget(hubOptions);
            catalog.Add(
                operationName,
                Describe(methodOptions, "Collects the stream of", method),
                async (IServiceProvider services, OperationInvocationContext invocation, CancellationToken cancellationToken) =>
                    await SignalRClientRunner.StreamAsync<TItem>(target, method, [], methodOptions, services, invocation, cancellationToken).ConfigureAwait(false),
                registration => Configure(registration, hubOptions, methodOptions));
        });
        return this;
    }

    private SignalRClientTarget CreateTarget(SignalRClientHubOptions hubOptions) =>
        _urlFactory is not null
            ? SignalRClientRunner.CreateTarget(_hubName, _urlFactory, hubOptions)
            : SignalRClientRunner.CreateTarget(_hubName, _url!, hubOptions);

    internal void Apply(OperationCatalogBuilder catalog)
    {
        if (_registrations.Count == 0)
        {
            throw new AgentSurfaceConfigurationException($"Hub '{_hubName}' has no registered methods; opt in to at least one.");
        }

        foreach (var registration in _registrations)
        {
            registration(catalog, Options);
        }
    }

    private SignalRClientMethodOptions Prepare(string method, Action<SignalRClientMethodOptions>? configure, out string operationName)
    {
        var options = new SignalRClientMethodOptions();
        configure?.Invoke(options);
        operationName = ValidateAndName(method, options);
        return options;
    }

    private SignalRClientStreamOptions PrepareStream(string method, Action<SignalRClientStreamOptions>? configure, out string operationName)
    {
        var options = new SignalRClientStreamOptions();
        configure?.Invoke(options);
        if (options.MaxItems < 1)
        {
            throw new AgentSurfaceConfigurationException("MaxItems must be at least 1.");
        }

        operationName = ValidateAndName(method, options);
        return options;
    }

    private string ValidateAndName(string method, SignalRClientMethodOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (options.MaxCapturedEvents < 0)
        {
            throw new AgentSurfaceConfigurationException("MaxCapturedEvents must not be negative.");
        }

        if (options.Timeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new AgentSurfaceConfigurationException("Timeout must be positive.");
        }

        return options.OperationName ?? $"signalr-{OperationNaming.ToKebabCase(_hubName)}-{OperationNaming.ToKebabCase(method)}";
    }

    private string Describe(SignalRClientMethodOptions options, string verb, string method) =>
        options.Description ?? $"{verb} hub method '{method}' on SignalR hub '{_hubName}' through an authenticated client connection.";

    private static void Configure(OperationRegistrationOptions registration, SignalRClientHubOptions hub, SignalRClientMethodOptions method)
    {
        registration.Category = hub.Category;
        registration.SafetyLevel = method.SafetyLevel ?? hub.SafetyLevel;
        method.ConfigureOperation?.Invoke(registration);
    }
}



