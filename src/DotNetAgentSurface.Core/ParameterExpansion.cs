using System.Collections;
using System.ComponentModel;
using System.Reflection;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Flattens one parameter-object parameter into individual operation parameters (one per constructor parameter and
/// public settable property) and rebuilds the object from the bound member values at invocation time.
/// </summary>
internal sealed class ParameterExpansion
{
    private const string RequiredMemberAttributeName = "System.Runtime.CompilerServices.RequiredMemberAttribute";

    private readonly ConstructorInfo? _constructor;
    private readonly IReadOnlyList<(OperationParameterDescriptor Member, ParameterInfo Parameter)> _constructorMembers;
    private readonly IReadOnlyList<(OperationParameterDescriptor Member, PropertyInfo Property)> _propertyMembers;

    private ParameterExpansion(
        string parameterName,
        Type type,
        ConstructorInfo? constructor,
        IReadOnlyList<(OperationParameterDescriptor, ParameterInfo)> constructorMembers,
        IReadOnlyList<(OperationParameterDescriptor, PropertyInfo)> propertyMembers)
    {
        ParameterName = parameterName;
        Type = type;
        _constructor = constructor;
        _constructorMembers = constructorMembers;
        _propertyMembers = propertyMembers;
    }

    public string ParameterName { get; }

    public Type Type { get; }

    public IEnumerable<OperationParameterDescriptor> Members =>
        _constructorMembers.Select(static pair => pair.Member).Concat(_propertyMembers.Select(static pair => pair.Member));

    /// <summary>Gets whether <paramref name="type"/> is a parameter object that can be expanded into individual parameters.</summary>
    public static bool CanExpand(Type type) =>
        !(type.IsPrimitive
          || type.IsEnum
          || type.IsArray
          || type.IsInterface
          || type.IsAbstract
          || type.IsPointer
          || type.IsByRef
          || type.ContainsGenericParameters
          || Nullable.GetUnderlyingType(type) is not null
          || type == typeof(string)
          || type == typeof(decimal)
          || type == typeof(object)
          || type == typeof(Guid)
          || type == typeof(DateTime)
          || type == typeof(DateTimeOffset)
          || type == typeof(TimeSpan)
          || type == typeof(Uri)
          || typeof(IEnumerable).IsAssignableFrom(type)
          || AmbientParameters.IsAmbient(type))
        && (type.IsValueType || type.GetConstructors(BindingFlags.Instance | BindingFlags.Public).Length > 0);

    public static ParameterExpansion Create(string operationName, ParameterInfo parameter)
    {
        var name = parameter.Name!;
        var type = parameter.ParameterType;
        if (!CanExpand(type))
        {
            throw new OperationCatalogException(
                $"Operation '{operationName}' cannot expand parameter '{name}': '{type.FullName}' is not a concrete parameter-object type with a public constructor.");
        }

        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public)
            .OrderByDescending(static candidate => candidate.GetParameters().Length)
            .ThenBy(static candidate => candidate.MetadataToken)
            .FirstOrDefault();
        var constructorParameters = constructor?.GetParameters() ?? [];
        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public);

        var constructorMembers = new List<(OperationParameterDescriptor, ParameterInfo)>();
        foreach (var constructorParameter in constructorParameters)
        {
            var memberName = constructorParameter.Name
                ?? throw new OperationCatalogException($"Operation '{operationName}' cannot expand parameter '{name}': a constructor parameter of '{type.FullName}' has no name.");
            var matchingProperty = properties.FirstOrDefault(property => string.Equals(property.Name, memberName, StringComparison.OrdinalIgnoreCase));
            var isNullable = NullabilityReader.IsNullable(constructorParameter);
            var hasDefault = constructorParameter.IsOptional;
            var defaultValue = hasDefault && constructorParameter.DefaultValue is not DBNull ? constructorParameter.DefaultValue : null;
            constructorMembers.Add((
                new OperationParameterDescriptor(
                    ToParameterName(memberName),
                    constructorParameter.ParameterType,
                    Describe(constructorParameter.GetCustomAttribute<DescriptionAttribute>(), matchingProperty),
                    isOptional: hasDefault || isNullable,
                    defaultValue,
                    isNullable,
                    name),
                constructorParameter));
        }

        var defaults = TryCreateProbeInstance(type, constructor);
        var propertyMembers = new List<(OperationParameterDescriptor, PropertyInfo)>();
        foreach (var property in properties)
        {
            if (property.SetMethod is not { IsPublic: true } || property.GetIndexParameters().Length > 0
                || constructorParameters.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isNullable = NullabilityReader.IsNullable(property);
            var probed = defaults is not null;
            object? defaultValue = null;
            if (probed)
            {
                try
                {
                    defaultValue = property.GetValue(defaults);
                }
                catch (TargetInvocationException)
                {
                    probed = false;
                }
            }

            // Without a probed value the initializers are unknown, so only an explicit `required` member is required.
            var isRequired = property.GetCustomAttributesData().Any(static attribute => attribute.AttributeType.FullName == RequiredMemberAttributeName)
                || (probed && !isNullable && defaultValue is null && !property.PropertyType.IsValueType)
                || (probed && HasNoInitializer(property.PropertyType, defaultValue));
            propertyMembers.Add((
                new OperationParameterDescriptor(
                    ToParameterName(property.Name),
                    property.PropertyType,
                    Describe(null, property),
                    isOptional: !isRequired,
                    defaultValue,
                    isNullable,
                    name),
                property));
        }

        return new ParameterExpansion(name, type, constructor, constructorMembers, propertyMembers);
    }

    public object? Compose(OperationDescriptor operation, Func<OperationParameterDescriptor, (bool Supplied, object? Value)> bind)
    {
        var arguments = new object?[_constructorMembers.Count];
        for (var index = 0; index < _constructorMembers.Count; index++)
        {
            var (member, parameter) = _constructorMembers[index];
            var (supplied, value) = bind(member);
            if (supplied)
            {
                arguments[index] = value;
            }
            else if (member.IsOptional)
            {
                var defaultValue = parameter.IsOptional && parameter.DefaultValue is not (DBNull or Missing) ? parameter.DefaultValue : null;
                arguments[index] = defaultValue ?? (parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null);
            }
            else
            {
                throw MissingInput(operation, member);
            }
        }

        var instance = _constructor is null ? Activator.CreateInstance(Type) : _constructor.Invoke(arguments);
        foreach (var (member, property) in _propertyMembers)
        {
            var (supplied, value) = bind(member);
            if (supplied)
            {
                property.SetValue(instance, value);
            }
            else if (member.IsRequired)
            {
                throw MissingInput(operation, member);
            }
        }

        return instance;
    }

    private static OperationBindingException MissingInput(OperationDescriptor operation, OperationParameterDescriptor member) =>
        new($"Required input '{member.Name}' was not provided for operation '{operation.Name}'.");

    private static string ToParameterName(string memberName) =>
        memberName.Length == 0 || char.IsLower(memberName[0])
            ? memberName
            : char.ToLowerInvariant(memberName[0]) + memberName.Substring(1);

    private static string? Describe(DescriptionAttribute? parameterDescription, PropertyInfo? property)
    {
        if (!string.IsNullOrWhiteSpace(parameterDescription?.Description))
        {
            return parameterDescription!.Description;
        }

        var propertyDescription = property?.GetCustomAttribute<DescriptionAttribute>()?.Description;
        return string.IsNullOrWhiteSpace(propertyDescription) ? null : propertyDescription;
    }

    // A bool switch defaults to false naturally; any other non-nullable value type left at default(T) (an empty Guid,
    // a zero id) has no meaningful default and must be supplied.
    private static bool HasNoInitializer(Type type, object? value) =>
        type.IsValueType
        && Nullable.GetUnderlyingType(type) is null
        && type != typeof(bool)
        && Equals(value, Activator.CreateInstance(type));

    // Builds an instance from constructor defaults (or default(T) placeholders) so property initializers can be read.
    private static object? TryCreateProbeInstance(Type type, ConstructorInfo? constructor)
    {
        try
        {
            if (constructor is null)
            {
                return Activator.CreateInstance(type);
            }

            var arguments = constructor.GetParameters()
                .Select(static parameter => parameter.IsOptional && parameter.DefaultValue is not (DBNull or Missing)
                    ? parameter.DefaultValue ?? (parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null)
                    : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null)
                .ToArray();
            return constructor.Invoke(arguments);
        }
        catch (Exception exception) when (exception is TargetInvocationException or MissingMethodException or MemberAccessException or ArgumentException)
        {
            return null;
        }
    }
}
