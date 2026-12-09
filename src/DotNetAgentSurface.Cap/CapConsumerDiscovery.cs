using System.Reflection;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;

namespace DotNetAgentSurface.Cap;

internal sealed record CapDiscoveredConsumer(
    CapConsumerDescriptor Descriptor,
    TopicAttribute Attribute,
    TopicAttribute? ClassAttribute,
    int PayloadParameterCount);

internal static class CapConsumerDiscovery
{
    private const BindingFlags MethodFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static IReadOnlyList<CapDiscoveredConsumer> Discover(IEnumerable<Assembly> assemblies, bool includeControllers)
    {
        var types = assemblies
            .Distinct()
            .SelectMany(GetLoadableTypes)
            .Where(type => IsConcreteClass(type) && (typeof(ICapSubscribe).IsAssignableFrom(type) || (includeControllers && Helper.IsController(type.GetTypeInfo()))))
            .OrderBy(type => type.FullName, StringComparer.Ordinal);

        var consumers = new List<CapDiscoveredConsumer>();
        foreach (var type in types)
        {
            consumers.AddRange(DescribeType(type));
        }

        return consumers;
    }

    public static IEnumerable<CapDiscoveredConsumer> DescribeType(Type type)
    {
        var classAttribute = type.GetCustomAttribute<TopicAttribute>(inherit: true);
        var methods = type.GetMethods(MethodFlags).OrderBy(method => method.Name, StringComparer.Ordinal);
        foreach (var method in methods)
        {
            IEnumerable<TopicAttribute> attributes = method.GetCustomAttributes<TopicAttribute>(inherit: true);
            if (classAttribute is null)
            {
                attributes = attributes.Where(attribute => !attribute.IsPartial && attribute.Name != null);
            }

            var parameters = BuildParameters(method);
            var payloadParameters = parameters.Where(parameter => !parameter.IsFromCap && !typeof(CapHeader).IsAssignableFrom(parameter.ParameterType)).ToArray();
            var payloadType = payloadParameters.Length == 1 ? payloadParameters[0].ParameterType : null;
            foreach (var attribute in attributes)
            {
                var topic = ResolveTopic(attribute, classAttribute);
                var descriptor = new CapConsumerDescriptor(
                    type,
                    method,
                    topic,
                    attribute.Group,
                    payloadType,
                    topic.IndexOf('*') >= 0 || topic.IndexOf('#') >= 0);
                yield return new CapDiscoveredConsumer(descriptor, attribute, classAttribute, payloadParameters.Length);
            }
        }
    }

    public static List<ParameterDescriptor> BuildParameters(MethodInfo method) =>
        method.GetParameters()
            .Select(parameter => new ParameterDescriptor
            {
                Name = parameter.Name!,
                ParameterType = parameter.ParameterType,
                IsFromCap = parameter.GetCustomAttributes(typeof(FromCapAttribute)).Any()
                    || typeof(CancellationToken).IsAssignableFrom(parameter.ParameterType),
            })
            .ToList();

    private static string ResolveTopic(TopicAttribute attribute, TopicAttribute? classAttribute) =>
        classAttribute is not null && attribute.IsPartial
            ? $"{classAttribute.Name.TrimEnd('.')}.{attribute.Name.TrimStart('.')}"
            : attribute.Name;

    private static bool IsConcreteClass(Type type) =>
        type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters;

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.Where(type => type is not null).Cast<Type>();
        }
    }
}
