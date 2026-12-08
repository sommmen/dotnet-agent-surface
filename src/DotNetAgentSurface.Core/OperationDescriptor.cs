using System.ComponentModel;
using System.Reflection;

namespace DotNetAgentSurface.Core;

public sealed class OperationDescriptor
{
    internal OperationDescriptor(
        MethodInfo method,
        AgentOperationAttribute operation,
        object? boundTarget = null,
        IReadOnlyList<object>? policyMetadata = null,
        IReadOnlyList<IOperationInvocationPolicy>? invocationPolicies = null,
        IOperationDocumentationSource? documentationSource = null,
        OperationDocumentationOptions? documentationOptions = null,
        OperationHints? hints = null,
        MethodInfo? documentationMethod = null,
        string? fallbackDescription = null,
        IReadOnlyCollection<string>? expandedParameters = null,
        IReadOnlyDictionary<string, Type>? parameterSchemaTypes = null)
    {
        Method = method;
        BoundTarget = boundTarget;
        Name = operation.Name;
        var documentation = documentationSource?.GetDocumentation(documentationMethod ?? method);
        Description = ResolveDescription(operation.Description, documentation, documentationOptions, fallbackDescription);
        Category = operation.Category;
        SafetyLevel = operation.SafetyLevel;
        Examples = Array.AsReadOnly(operation.Examples);
        Aliases = Array.AsReadOnly(operation.Aliases);
        IsIdempotent = operation.IsIdempotent;
        Hints = (hints ?? OperationHints.Empty).WithFallback(operation.GetHints());
        Surfaces = operation.Surfaces;
        PolicyMetadata = Array.AsReadOnly((policyMetadata ?? []).ToArray());
        InvocationPolicies = Array.AsReadOnly((invocationPolicies ?? []).ToArray());
        MethodParameters = Array.AsReadOnly(method.GetParameters().Select(parameter =>
        {
            var paramName = parameter.Name ?? throw new ArgumentException($"Method parameter at index {Array.IndexOf(method.GetParameters(), parameter)} has no name.");
            Type? schemaType = null;
            parameterSchemaTypes?.TryGetValue(paramName, out schemaType);
            return new OperationParameterDescriptor(parameter, ResolveParameterDescription(parameter, documentation, paramName), schemaType);
        }).ToArray());
        ValidateSchemaTypes(Name, method, parameterSchemaTypes);
        Expansions = CreateExpansions(Name, method, expandedParameters);
        Parameters = Expansions.Count == 0
            ? MethodParameters
            : Array.AsReadOnly(MethodParameters
                .SelectMany(parameter => Expansions.TryGetValue(parameter.Name, out var expansion) ? expansion.Members : [parameter])
                .ToArray());
        EnsureUniqueParameterNames();
        AssignPositions(operation.PositionalParameters);
    }

    private void AssignPositions(IReadOnlyList<string> positionalParameters)
    {
        for (var index = 0; index < positionalParameters.Count; index++)
        {
            var name = positionalParameters[index];
            var parameter = Parameters.FirstOrDefault(candidate => !candidate.IsAmbient && candidate.Name == name)
                ?? throw new OperationCatalogException($"Operation '{Name}' cannot make parameter '{name}' positional: it is not a caller-facing input of the operation.");
            if (parameter.Position is not null)
            {
                throw new OperationCatalogException($"Operation '{Name}' lists positional parameter '{name}' more than once.");
            }

            if (index < positionalParameters.Count - 1 && IsCollection(parameter.ParameterType))
            {
                throw new OperationCatalogException($"Operation '{Name}' cannot make collection parameter '{name}' positional unless it is the last positional parameter.");
            }

            parameter.Position = index;
        }
    }

    private static bool IsCollection(Type type)
    {
        if (OperationTypeNames.IsJsonDocumentType(type))
        {
            return false;
        }

        if (type.IsArray)
        {
            return true;
        }

        return type != typeof(string)
            && type.IsGenericType
            && type.GetGenericArguments() is { Length: 1 } arguments
            && typeof(IEnumerable<>).MakeGenericType(arguments[0]).IsAssignableFrom(type);
    }

    private static void ValidateSchemaTypes(string operationName, MethodInfo method, IReadOnlyDictionary<string, Type>? parameterSchemaTypes)
    {
        foreach (var parameterName in parameterSchemaTypes?.Keys ?? [])
        {
            if (!method.GetParameters().Any(candidate => candidate.Name == parameterName))
            {
                throw new OperationCatalogException($"Operation '{operationName}' cannot set a schema type for parameter '{parameterName}': the method has no parameter with that name.");
            }
        }
    }

    private static IReadOnlyDictionary<string, ParameterExpansion> CreateExpansions(string operationName, MethodInfo method, IReadOnlyCollection<string>? expandedParameters)
    {
        var expansions = new Dictionary<string, ParameterExpansion>(StringComparer.Ordinal);
        foreach (var parameterName in expandedParameters ?? [])
        {
            var parameter = method.GetParameters().FirstOrDefault(candidate => candidate.Name == parameterName)
                ?? throw new OperationCatalogException($"Operation '{operationName}' cannot expand parameter '{parameterName}': the method has no parameter with that name.");
            expansions[parameterName] = ParameterExpansion.Create(operationName, parameter);
        }

        return expansions;
    }

    private void EnsureUniqueParameterNames()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in Parameters.Where(static parameter => !parameter.IsAmbient))
        {
            if (!seen.Add(OperationNaming.ToMatchKey(parameter.Name)))
            {
                throw new OperationCatalogException($"Operation '{Name}' has more than one input named '{parameter.Name}' after parameter expansion.");
            }
        }
    }

    /// <summary>
    /// A <see cref="DescriptionAttribute"/> on the parameter wins over the XML documentation <c>&lt;param&gt;</c> text;
    /// the XML text is the fallback when the attribute is absent or blank.
    /// </summary>
    private static string? ResolveParameterDescription(ParameterInfo parameter, OperationDocumentation? documentation, string paramName)
    {
        var attributeDescription = parameter.GetCustomAttribute<DescriptionAttribute>(inherit: false)?.Description;
        if (!string.IsNullOrWhiteSpace(attributeDescription))
        {
            return attributeDescription;
        }

        return documentation?.Parameters.TryGetValue(paramName, out var description) == true ? description : null;
    }

    private static string ResolveDescription(string? explicitDescription, OperationDocumentation? documentation, OperationDocumentationOptions? options, string? fallbackDescription)
    {
        if (explicitDescription is not null)
        {
            return explicitDescription;
        }

        var summary = documentation?.Summary;
        var remarks = documentation?.Remarks;
        if (options?.IncludeRemarks == true && !string.IsNullOrWhiteSpace(remarks))
        {
            return string.IsNullOrWhiteSpace(summary) ? remarks! : summary + " " + remarks;
        }

        if (!string.IsNullOrWhiteSpace(summary))
        {
            return summary!;
        }

        return string.IsNullOrWhiteSpace(fallbackDescription) ? string.Empty : fallbackDescription!;
    }

    public string Name { get; }

    public string Description { get; }

    public string? Category { get; }

    /// <summary>
    /// Gets the advertised safety level for this operation. See <see cref="AgentSafetyLevel"/> for why this is
    /// metadata only and must be paired with a confirmation-enforcing <see cref="IOperationInvocationPolicy"/>
    /// to actually be enforced by <see cref="OperationInvoker"/>.
    /// </summary>
    public AgentSafetyLevel SafetyLevel { get; }

    public IReadOnlyList<string> Examples { get; }

    public IReadOnlyList<string> Aliases { get; }

    public bool IsIdempotent { get; }

    /// <summary>Gets the independent descriptive hints (title, read-only, destructive, idempotent, open-world) for this operation.</summary>
    public OperationHints Hints { get; }
    /// <summary>Gets the adapter surfaces this operation is exposed on.</summary>
    public AgentSurfaces Surfaces { get; }

    /// <summary>Returns whether this operation is exposed on <paramref name="surface"/>. <see cref="AgentSurface.Unknown"/> matches every operation that is exposed anywhere.</summary>
    public bool IsAvailableOn(AgentSurface surface) => surface switch
    {
        AgentSurface.Mcp => (Surfaces & AgentSurfaces.Mcp) != 0,
        AgentSurface.Cli => (Surfaces & AgentSurfaces.Cli) != 0,
        _ => Surfaces != AgentSurfaces.None,
    };

    public MethodInfo Method { get; }

    internal object? BoundTarget { get; }

    public Type? ServiceType => Method.IsStatic ? null : Method.DeclaringType;

    /// <summary>
    /// Gets the caller-facing inputs. A parameter registered through <see cref="OperationRegistrationOptions.ExpandedParameters"/>
    /// is replaced by one entry per member of its type; see <see cref="OperationParameterDescriptor.ExpandedFrom"/>.
    /// </summary>
    public IReadOnlyList<OperationParameterDescriptor> Parameters { get; }

    internal IReadOnlyList<OperationParameterDescriptor> MethodParameters { get; }

    internal IReadOnlyDictionary<string, ParameterExpansion> Expansions { get; }

    /// <summary>Host-defined metadata consumed by invocation policies.</summary>
    public IReadOnlyList<object> PolicyMetadata { get; }

    /// <summary>Policies attached by the source that registered this operation.</summary>
    public IReadOnlyList<IOperationInvocationPolicy> InvocationPolicies { get; }

    public Type DeclaredReturnType => Method.ReturnType;
}

public sealed class OperationParameterDescriptor
{
    internal OperationParameterDescriptor(ParameterInfo parameter, string? description = null, Type? schemaType = null)
    {
        SchemaType = schemaType;
        Name = parameter.Name ?? throw new ArgumentException("Operation parameters must have names.", nameof(parameter));
        Description = description;
        ParameterType = parameter.ParameterType;
        IsOptional = parameter.IsOptional;
        DefaultValue = parameter.IsOptional ? parameter.DefaultValue : null;
        IsCancellationToken = parameter.ParameterType == typeof(CancellationToken);
        IsAmbient = AmbientParameters.IsAmbient(parameter.ParameterType);
        IsNullable = NullabilityReader.IsNullable(parameter);
    }

    internal OperationParameterDescriptor(string name, Type parameterType, string? description, bool isOptional, object? defaultValue, bool isNullable, string expandedFrom)
    {
        Name = name;
        Description = description;
        ParameterType = parameterType;
        IsOptional = isOptional;
        DefaultValue = defaultValue;
        IsNullable = isNullable;
        ExpandedFrom = expandedFrom;
    }

    /// <summary>
    /// Gets the name of the method parameter whose type this input is a member of, or <see langword="null"/> when the input is
    /// a method parameter itself.
    /// </summary>
    public string? ExpandedFrom { get; }

    public string Name { get; }

    public string? Description { get; }

    /// <summary>
    /// Gets the zero-based position of this input among the operation's positional parameters (see
    /// <see cref="OperationRegistrationOptions.PositionalParameters"/>), or <see langword="null"/> when it is not positional.
    /// </summary>
    public int? Position { get; internal set; }

    public Type ParameterType { get; }

    /// <summary>
    /// Gets the declared model type a JSON-valued input (for example an API Explorer request body) is deserialized into by the
    /// target, used for display and input schemas. It is <see langword="null"/> when <see cref="ParameterType"/> is the model.
    /// </summary>
    public Type? SchemaType { get; }

    public bool IsOptional { get; }

    public object? DefaultValue { get; }

    public bool IsCancellationToken { get; }

    /// <summary>
    /// Gets a value indicating whether the parameter is supplied by the host (cancellation token, <see cref="IServiceProvider"/>,
    /// <see cref="IOperationContext"/>, <see cref="OperationInvocationContext"/>, <see cref="IOperationProgress"/>, <see cref="System.Security.Claims.ClaimsPrincipal"/> and the MCP
    /// SDK request types) instead of by the caller. Ambient parameters are excluded from schemas, help and skill output.
    /// </summary>
    public bool IsAmbient { get; }

    public bool IsNullable { get; }

    /// <summary>
    /// Gets a value indicating whether the caller must supply the parameter: it is not ambient and has no default value. This
    /// is exactly the <c>required</c> list of the generated MCP input schema, so the CLI and MCP agree.
    /// </summary>
    public bool IsRequired => !IsAmbient && !IsOptional;
}
