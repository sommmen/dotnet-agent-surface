using System.Reflection;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Fluent, EF Core-style builder that composes an <see cref="OperationCatalog"/> from attributed service
/// types (see <see cref="OperationCatalog.Discover(Type[])"/>) and explicit delegate-based registrations. Delegate
/// registrations are useful when a method cannot carry an <see cref="AgentOperationAttribute"/> (third-party
/// types) or when an operation is assembled ad hoc at runtime.
/// </summary>
public sealed class OperationCatalogBuilder
{
    private readonly List<OperationDescriptor> _operations = [];
    private IOperationDocumentationSource? _documentation;
    private OperationDocumentationOptions? _documentationOptions;

    /// <summary>
    /// Discovers every <see cref="AgentOperationAttribute"/>-annotated public method on <paramref name="serviceType"/>,
    /// identical to how <see cref="OperationCatalog.Discover(Type[])"/> treats a single type.
    /// </summary>
    public OperationCatalogBuilder AddFromType(Type serviceType)
    {
        Guard.ThrowIfNull(serviceType);

        _operations.AddRange(OperationCatalog.DiscoverOperations(serviceType, _documentation, _documentationOptions));
        return this;
    }

    /// <summary>
    /// Generic convenience overload of <see cref="AddFromType(Type)"/>.
    /// </summary>
    public OperationCatalogBuilder AddFromType<TService>() => AddFromType(typeof(TService));

    public OperationCatalogBuilder UseDocumentation(IOperationDocumentationSource source, OperationDocumentationOptions? options = null)
    {
        _documentation = source ?? throw new ArgumentNullException(nameof(source));
        _documentationOptions = options;
        return this;
    }

    public OperationCatalogBuilder UseXmlDocumentation(OperationDocumentationOptions? options = null)
        => UseDocumentation(XmlOperationDocumentationSource.ProbeAppBaseDirectory(), options);

    /// <summary>
    /// Registers an operation directly from a delegate rather than an attributed method. The delegate's
    /// parameters become the operation's parameters, and its underlying <see cref="Delegate.Method"/> feeds
    /// the same invocation pipeline used by attribute-discovered operations (<see cref="OperationInvoker"/>
    /// invokes <c>operation.Method.Invoke(target, arguments)</c> unchanged). The delegate's bound target, when
    /// present, is retained and invoked directly; otherwise static delegates need no service resolution and
    /// unbound instance methods are resolved from the invoker's <see cref="IServiceProvider"/>, exactly like
    /// attribute discovery. The supplied <paramref name="description"/> is explicit text and is never replaced
    /// by XML documentation.
    /// </summary>
    public OperationCatalogBuilder Add(
        string name,
        string description,
        Delegate implementation,
        Action<OperationRegistrationOptions>? configure = null)
    {
        Guard.ThrowIfNullOrWhiteSpace(name);
        Guard.ThrowIfNullOrWhiteSpace(description);
        Guard.ThrowIfNull(implementation);

        return AddCore(implementation.Method, implementation.Target, name, description, configure);
    }

    /// <summary>
    /// Registers an operation from a delegate whose description is resolved through the builder's documentation
    /// source (see <see cref="UseDocumentation"/>) instead of being supplied explicitly: the <c>&lt;summary&gt;</c> of
    /// <see cref="OperationRegistrationOptions.DocumentationMethod"/> (default: the delegate's own method), then
    /// <see cref="OperationRegistrationOptions.FallbackDescription"/>, then an empty description that surfaces as an
    /// <see cref="OperationCatalog.DocumentationDiagnostics"/> entry. Otherwise identical to
    /// <see cref="Add(string, string, Delegate, Action{OperationRegistrationOptions}?)"/>.
    /// </summary>
    public OperationCatalogBuilder Add(
        string name,
        Delegate implementation,
        Action<OperationRegistrationOptions>? configure = null)
    {
        Guard.ThrowIfNullOrWhiteSpace(name);
        Guard.ThrowIfNull(implementation);

        return AddCore(implementation.Method, implementation.Target, name, null, configure);
    }

    /// <summary>
    /// Registers an operation from a method without binding a target. Instance methods are invoked on a service of the
    /// declaring type that the <see cref="OperationInvoker"/> resolves from the (request-scoped) service provider for each call.
    /// The supplied <paramref name="description"/> is explicit text and is never replaced by XML documentation.
    /// </summary>
    public OperationCatalogBuilder AddMethod(
        MethodInfo method,
        string name,
        string description,
        Action<OperationRegistrationOptions>? configure = null)
    {
        Guard.ThrowIfNull(method);
        Guard.ThrowIfNullOrWhiteSpace(name);
        Guard.ThrowIfNullOrWhiteSpace(description);

        return AddCore(method, null, name, description, configure);
    }

    /// <summary>
    /// Registers an operation from a method without binding a target, resolving its description through the builder's
    /// documentation source exactly like <see cref="Add(string, Delegate, Action{OperationRegistrationOptions}?)"/>.
    /// </summary>
    public OperationCatalogBuilder AddMethod(
        MethodInfo method,
        string name,
        Action<OperationRegistrationOptions>? configure = null)
    {
        Guard.ThrowIfNull(method);
        Guard.ThrowIfNullOrWhiteSpace(name);

        return AddCore(method, null, name, null, configure);
    }

    private OperationCatalogBuilder AddCore(
        MethodInfo method,
        object? target,
        string name,
        string? explicitDescription,
        Action<OperationRegistrationOptions>? configure)
    {
        var options = new OperationRegistrationOptions();
        configure?.Invoke(options);

        var attribute = new AgentOperationAttribute(name, explicitDescription)
        {
            Category = options.Category,
            SafetyLevel = options.SafetyLevel,
            Examples = [.. options.Examples],
            Aliases = [.. options.Aliases],
            IsIdempotent = options.IsIdempotent,
            Surfaces = options.Surfaces,
            PositionalParameters = [.. options.PositionalParameters]
        };

        var resolvesFromDocumentation = explicitDescription is null;
        _operations.Add(new OperationDescriptor(
            method,
            attribute,
            target,
            options.PolicyMetadata,
            options.InvocationPolicies,
            resolvesFromDocumentation ? _documentation : null,
            resolvesFromDocumentation ? _documentationOptions : null,
            new OperationHints(options.Title, options.ReadOnly, options.Destructive, options.Idempotent, options.OpenWorld),
            resolvesFromDocumentation ? options.DocumentationMethod : null,
            resolvesFromDocumentation ? options.FallbackDescription : null,
            options.ExpandedParameters,
            options.ParameterSchemaTypes));
        return this;
    }

    /// <summary>
    /// Sorts, validates, and finalizes the registered operations into an <see cref="OperationCatalog"/>,
    /// applying the same ordering and name/alias uniqueness guarantees as <see cref="OperationCatalog.Discover(Type[])"/>.
    /// </summary>
    public OperationCatalog Build() => OperationCatalog.CreateCatalog(_operations, _documentationOptions);
}

/// <summary>
/// Fluent configuration surface for <see cref="OperationCatalogBuilder.Add(string, string, Delegate, Action{OperationRegistrationOptions}?)"/>, mirroring the optional
/// properties available on <see cref="AgentOperationAttribute"/>.
/// </summary>
public sealed class OperationRegistrationOptions
{
    public string? Category { get; set; }

    public AgentSafetyLevel SafetyLevel { get; set; } = AgentSafetyLevel.Safe;

    public List<string> Examples { get; } = [];

    public List<string> Aliases { get; } = [];

    /// <summary>
    /// Mirrors <see cref="OperationDescriptor.IsIdempotent"/>: whether repeated invocations with the same
    /// inputs are safe (no additional side effects beyond the first successful call). Defaults to
    /// <see langword="false"/>, matching <see cref="AgentOperationAttribute.IsIdempotent"/>.
    /// </summary>
    public bool IsIdempotent { get; set; }

    /// <summary>Human-readable title advertised to hosts that support one. Not advertised when <see langword="null"/>.</summary>
    public string? Title { get; set; }

    /// <summary>Read-only hint. Independent of <see cref="SafetyLevel"/>; not advertised when <see langword="null"/>.</summary>
    public bool? ReadOnly { get; set; }

    /// <summary>Destructive hint. Independent of <see cref="SafetyLevel"/>; not advertised when <see langword="null"/>.</summary>
    public bool? Destructive { get; set; }

    /// <summary>Idempotent hint. Independent of <see cref="IsIdempotent"/>; not advertised when <see langword="null"/>.</summary>
    public bool? Idempotent { get; set; }

    /// <summary>Open-world hint. Not advertised when <see langword="null"/>.</summary>
    public bool? OpenWorld { get; set; }

    /// <summary>
    /// Method whose XML documentation supplies the description of registrations made without an explicit one. Defaults to
    /// the registered method itself; set it when that method is only a wrapper (for example a generated endpoint invoker)
    /// and the documented member is another one. Ignored when a description is passed explicitly.
    /// </summary>
    public MethodInfo? DocumentationMethod { get; set; }

    /// <summary>
    /// Description used when a registration made without an explicit one has no XML <c>&lt;summary&gt;</c>.
    /// Ignored when a description is passed explicitly.
    /// </summary>
    public string? FallbackDescription { get; set; }

    /// <summary>Mirrors <see cref="AgentOperationAttribute.Surfaces"/>: the adapter surfaces the operation is exposed on. Defaults to <see cref="AgentSurfaces.All"/>.</summary>
    public AgentSurfaces Surfaces { get; set; } = AgentSurfaces.All;

    /// <summary>
    /// Mirrors <see cref="AgentOperationAttribute.PositionalParameters"/>: names of caller-facing parameters (after
    /// <see cref="ExpandedParameters"/> expansion) the CLI also accepts as bare, ordered arguments, so <c>get order/1</c> equals
    /// <c>get --path order/1</c>. Only the last entry may be a collection; it receives every remaining positional token.
    /// An unknown, ambient or repeated name makes registration throw <see cref="OperationCatalogException"/>.
    /// </summary>
    public List<string> PositionalParameters { get; } = [];

    /// <summary>Metadata made available to invocation policies without exposing it as operation input.</summary>
    public List<object> PolicyMetadata { get; } = [];

    /// <summary>Policies that apply specifically to this source registration.</summary>
    public List<IOperationInvocationPolicy> InvocationPolicies { get; } = [];

    /// <summary>
    /// Names of parameter-object parameters to expand into one input per constructor parameter and public settable
    /// property of their type, so the CLI shows <c>--store-id</c> instead of one JSON-valued flag and the MCP input schema
    /// stays flat. A member is required when it is non-nullable and has no default value.
    /// </summary>
    public List<string> ExpandedParameters { get; } = [];

    /// <summary>
    /// Declared model types of JSON-valued parameters, keyed by method parameter name (for example <c>body</c> mapped to the
    /// request model of an API Explorer endpoint). They surface as <see cref="OperationParameterDescriptor.SchemaType"/>.
    /// A key that names no parameter makes registration throw <see cref="OperationCatalogException"/>.
    /// </summary>
    public Dictionary<string, Type> ParameterSchemaTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns whether a parameter of <paramref name="type"/> can be listed in <see cref="ExpandedParameters"/>: a concrete,
    /// non-collection object type with a public constructor and at least one constructor parameter, public settable property or
    /// public writable field. Scalars such as <see cref="string"/> or <see cref="Guid"/> cannot.
    /// </summary>
    public static bool CanExpand(Type type) => ParameterExpansion.CanExpand(type ?? throw new ArgumentNullException(nameof(type)));
}
