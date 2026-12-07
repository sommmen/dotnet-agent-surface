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
    private const string DataAnnotationsRequiredAttributeName = "System.ComponentModel.DataAnnotations.RequiredAttribute";

    private readonly ConstructorInfo? _constructor;
    private readonly IReadOnlyList<(OperationParameterDescriptor Member, ParameterInfo Parameter)> _constructorMembers;
    private readonly IReadOnlyList<(OperationParameterDescriptor Member, MemberInfo Target)> _propertyMembers;

    private ParameterExpansion(
        string parameterName,
        Type type,
        ConstructorInfo? constructor,
        IReadOnlyList<(OperationParameterDescriptor, ParameterInfo)> constructorMembers,
        IReadOnlyList<(OperationParameterDescriptor, MemberInfo)> propertyMembers)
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
    public static bool CanExpand(Type type) => IsParameterObjectType(type) && HasExpandableMembers(type);

    private static bool IsParameterObjectType(Type type) =>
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
        if (!IsParameterObjectType(type))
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
        var propertyMembers = new List<(OperationParameterDescriptor, MemberInfo)>();
        foreach (var member in SettableMembers(type))
        {
            if (constructorParameters.Any(candidate => string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var memberType = MemberType(member);
            var isNullable = member is PropertyInfo property ? NullabilityReader.IsNullable(property) : NullabilityReader.IsNullable((FieldInfo)member);
            var probed = defaults is not null;
            object? defaultValue = null;
            if (probed)
            {
                try
                {
                    defaultValue = GetValue(member, defaults);
                }
                catch (TargetInvocationException)
                {
                    probed = false;
                }
            }

            // Without a probed value the initializers are unknown, so only an explicitly required member is required.
            var isRequired = IsMarkedRequired(member)
                || (probed && !isNullable && defaultValue is null && !memberType.IsValueType)
                || (probed && memberType == typeof(Guid) && Equals(defaultValue, Guid.Empty));
            propertyMembers.Add((
                new OperationParameterDescriptor(
                    ToParameterName(member.Name),
                    memberType,
                    Describe(null, member),
                    isOptional: !isRequired,
                    defaultValue,
                    isNullable,
                    name),
                member));
        }

        if (constructorMembers.Count == 0 && propertyMembers.Count == 0)
        {
            throw new OperationCatalogException(
                $"Operation '{operationName}' cannot expand parameter '{name}': '{type.FullName}' has no constructor parameters, public settable properties or public writable fields.");
        }

        return new ParameterExpansion(name, type, constructor, constructorMembers, propertyMembers);
    }

    private static IEnumerable<MemberInfo> SettableMembers(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(static property => property.SetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0)
            .Cast<MemberInfo>()
            .Concat(type.GetFields(BindingFlags.Instance | BindingFlags.Public).Where(static field => !field.IsInitOnly && !field.IsLiteral));

    private static bool HasExpandableMembers(Type type) =>
        type.GetConstructors(BindingFlags.Instance | BindingFlags.Public).Any(static constructor => constructor.GetParameters().Length > 0)
        || SettableMembers(type).Any();

    private static Type MemberType(MemberInfo member) => member is PropertyInfo property ? property.PropertyType : ((FieldInfo)member).FieldType;

    private static object? GetValue(MemberInfo member, object? instance) =>
        member is PropertyInfo property ? property.GetValue(instance) : ((FieldInfo)member).GetValue(instance);

    private static bool IsMarkedRequired(MemberInfo member) =>
        member.GetCustomAttributesData().Any(static attribute => attribute.AttributeType.FullName is RequiredMemberAttributeName or DataAnnotationsRequiredAttributeName);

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
        foreach (var (member, target) in _propertyMembers)
        {
            var (supplied, value) = bind(member);
            if (supplied)
            {
                if (target is PropertyInfo property)
                {
                    property.SetValue(instance, value);
                }
                else
                {
                    ((FieldInfo)target).SetValue(instance, value);
                }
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

    private static string? Describe(DescriptionAttribute? parameterDescription, MemberInfo? property)
    {
        if (!string.IsNullOrWhiteSpace(parameterDescription?.Description))
        {
            return parameterDescription!.Description;
        }

        var propertyDescription = property?.GetCustomAttribute<DescriptionAttribute>()?.Description;
        return string.IsNullOrWhiteSpace(propertyDescription) ? null : propertyDescription;
    }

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
