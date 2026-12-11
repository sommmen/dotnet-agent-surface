using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hosting;

/// <summary>A consumer flag declared with <see cref="AgentSurfaceCliHostOptions.Flags"/>.</summary>
/// <param name="Name">The flag, for example <c>--auto-login</c>.</param>
/// <param name="Description">Text for the generated skill documentation.</param>
/// <param name="ValueName">The value placeholder, for example <c>jwt</c>; <see langword="null"/> for a boolean flag.</param>
public sealed record AgentSurfaceCliFlag(string Name, string? Description = null, string? ValueName = null)
{
    internal string Key => OperationNaming.ToMatchKey(Name.TrimStart('-'));
}

/// <summary>The consumer flags found on the command line. They are removed from the arguments before commands are parsed.</summary>
public sealed class AgentSurfaceCliFlags
{
    internal static AgentSurfaceCliFlags Empty { get; } = new([]);

    private readonly Dictionary<string, string?> _values;

    internal AgentSurfaceCliFlags(Dictionary<string, string?> values) => _values = values;

    /// <summary>Returns whether the flag was present.</summary>
    public bool Has(string name) => _values.ContainsKey(OperationNaming.ToMatchKey(name.TrimStart('-')));

    /// <summary>Returns the flag's value, or <see langword="null"/> when it was absent or has no value.</summary>
    public string? Get(string name) => _values.GetValueOrDefault(OperationNaming.ToMatchKey(name.TrimStart('-')));
}

/// <summary>What the host knows about the run before the catalog and services are built.</summary>
/// <param name="Args">The arguments with the consumer flags removed.</param>
/// <param name="IsCatalogOnly">Whether the command only needs the catalog (help, <c>generate</c>, <c>check</c>, <c>skill</c> or a declared extra command), so a cheap tooling graph is enough.</param>
/// <param name="Environment">The environment name, read from <c>DOTNET_ENVIRONMENT</c> then <c>ASPNETCORE_ENVIRONMENT</c>.</param>
/// <param name="Flags">The consumer flags.</param>
public sealed record AgentSurfaceCliContext(string[] Args, bool IsCatalogOnly, string Environment, AgentSurfaceCliFlags Flags)
{
    /// <summary>
    /// Gets the operation the command line selected. It is set on the context passed to the services factory, which runs only
    /// once an operation has been selected, so a host with several service graphs can pick one per operation or category.
    /// It is <see langword="null"/> on the context passed to the catalog factory and <see cref="AgentSurfaceCliHostOptions.OnFlagsParsed"/>.
    /// </summary>
    public OperationDescriptor? Operation { get; init; }

    /// <summary>Gets the selected operation's category, or <see langword="null"/> when no operation is selected or it has none.</summary>
    public string? Category => Operation?.Category;
}

/// <summary>What a credential resolver can use when an operation is about to run.</summary>
/// <param name="Services">The lazy service provider; using it builds the application graph.</param>
/// <param name="Flags">The consumer flags.</param>
/// <param name="Environment">The environment name.</param>
public sealed record AgentSurfaceCliCredentialContext(IServiceProvider Services, AgentSurfaceCliFlags Flags, string Environment);

/// <summary>Exposes the credential the host resolved for the current run.</summary>
public interface ICliCredentialAccessor
{
    /// <summary>Gets the credential, or <see langword="null"/> when none was supplied or resolved yet.</summary>
    string? Credential { get; }
}

/// <summary>A settable <see cref="ICliCredentialAccessor"/> to share between the host and the services that need the credential.</summary>
public sealed class CliCredentialAccessor : ICliCredentialAccessor
{
    private volatile string? _credential;

    /// <inheritdoc />
    public string? Credential
    {
        get => _credential;
        set => _credential = value;
    }
}

/// <summary>Configures the global credential option of <see cref="AgentSurfaceCliHost"/>.</summary>
public sealed class AgentSurfaceCliCredentialOptions
{
    /// <summary>Gets or sets the flag, for example <c>--token</c>. Required.</summary>
    public string Flag { get; set; } = "--token";

    /// <summary>Gets or sets the value placeholder shown in the skill documentation. Defaults to <c>token</c>.</summary>
    public string ValueName { get; set; } = "token";

    /// <summary>Gets or sets the environment variable used when the flag is absent.</summary>
    public string? EnvironmentVariable { get; set; }

    /// <summary>Gets or sets the description shown in help and the skill documentation.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// Gets or sets a resolver that runs only when an operation is about to run and neither the flag nor the environment
    /// variable supplied a credential, for example to mint a development token from the application's services.
    /// Throw <see cref="AgentSurfaceConfigurationException"/> to report a usage error with one line.
    /// </summary>
    public Func<AgentSurfaceCliCredentialContext, CancellationToken, ValueTask<string?>>? Resolver { get; set; }

    /// <summary>Gets or sets the accessor updated with the resolved credential before the operation runs.</summary>
    public CliCredentialAccessor? Accessor { get; set; }
}

/// <summary>Refuses to run against selected environments unless explicitly overridden.</summary>
public sealed class AgentSurfaceCliEnvironmentGuard
{
    /// <summary>Gets the refused environment names. A name matches an environment that equals it or starts with it, ignoring case.</summary>
    public List<string> RefusedEnvironments { get; } = [];

    /// <summary>Gets or sets the environment variable that, set to <c>true</c>, allows a refused environment.</summary>
    public string? OverrideEnvironmentVariable { get; set; }

    /// <summary>Gets or sets the environment used when neither <c>DOTNET_ENVIRONMENT</c> nor <c>ASPNETCORE_ENVIRONMENT</c> is set. Defaults to <c>Production</c>, like ASP.NET Core.</summary>
    public string DefaultEnvironment { get; set; } = "Production";

    /// <summary>Gets or sets whether both environment variables are set to the resolved name before anything is built. Defaults to <see langword="true"/>.</summary>
    public bool PinEnvironment { get; set; } = true;
}
