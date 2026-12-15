namespace DotNetAgentSurface.Hosting;

/// <summary>The wire protocol spoken by <c>AgentSurfaceCliHost.ServeAsync</c>.</summary>
public enum AgentSurfaceCliServeProtocol
{
    /// <summary>One UTF-8 JSON request per line on the input and one JSON response per line on the output.</summary>
    JsonLines,

    /// <summary>A Model Context Protocol server over standard input and output.</summary>
    McpStdio,
}

/// <summary>Options for <c>AgentSurfaceCliHost.ServeAsync</c>, a resident host that serves many calls from one process.</summary>
public sealed class AgentSurfaceCliServeOptions
{
    private TimeSpan _idleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets the protocol. Defaults to <see cref="AgentSurfaceCliServeProtocol.JsonLines"/>.</summary>
    public AgentSurfaceCliServeProtocol Protocol { get; set; } = AgentSurfaceCliServeProtocol.JsonLines;

    /// <summary>
    /// Gets or sets how long the host waits for the next request before it stops with exit code 0. The countdown is
    /// suspended while a call runs. Must be positive and no longer than about 49 days; defaults to five minutes.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive or is longer than the supported maximum.</exception>
    public TimeSpan IdleTimeout
    {
        get => _idleTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
            _idleTimeout = value;
        }
    }

    /// <summary>Gets or sets the reader for JSON-lines requests. Defaults to the process standard input captured when serving starts.</summary>
    public TextReader? Input { get; set; }

    /// <summary>
    /// Gets or sets the writer for protocol responses. Defaults to <see cref="AgentSurfaceCliHostOptions.Output"/>, then to the
    /// process standard output captured when serving starts.
    /// </summary>
    public TextWriter? Output { get; set; }

    /// <summary>
    /// Gets or sets whether serving must run from a prepared snapshot of the application. Defaults to <see langword="true"/>;
    /// tests and hosts that manage their own deployment set it to <see langword="false"/>.
    /// </summary>
    public bool RequireSnapshot { get; set; } = true;

    internal Stream? InputStream { get; set; }

    internal Stream? OutputStream { get; set; }

    internal string? SnapshotDirectoryOverride { get; set; }

    internal string? EntryFileNameOverride { get; set; }
}
