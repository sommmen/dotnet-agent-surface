using System.Reflection;
using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Cap;

/// <summary>Registers operations that run CAP consumers directly, without the broker or storage.</summary>
public static class CapConsumerOperationCatalogBuilderExtensions
{
    private static readonly MethodInfo CreateTypedRunDelegateMethod =
        typeof(CapConsumerOperationCatalogBuilderExtensions).GetMethod(nameof(CreateTypedRunDelegate), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Discovers <c>[CapSubscribe]</c> methods in <paramref name="assemblies"/> by reflection and registers one typed
    /// operation per consumer topic that runs the handler in-process through CAP's subscribe invoker.
    /// </summary>
    public static OperationCatalogBuilder AddCapConsumerOperations(
        this OperationCatalogBuilder builder,
        IEnumerable<Assembly> assemblies,
        Action<CapConsumerRegistrationOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (assemblies is null)
        {
            throw new ArgumentNullException(nameof(assemblies));
        }

        var options = new CapConsumerRegistrationOptions();
        configure?.Invoke(options);

        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var consumer in CapConsumerDiscovery.Discover(assemblies, options.IncludeControllers))
        {
            var descriptor = consumer.Descriptor;
            if (options.Exclude?.Invoke(descriptor) == true)
            {
                continue;
            }

            if (descriptor.IsWildcard)
            {
                Skip(options, descriptor, $"Wildcard topic '{descriptor.Topic}' has no literal name; use the run-cap-consumer operation instead.");
                continue;
            }

            if (consumer.PayloadParameterCount > 1)
            {
                Skip(options, descriptor, "The handler has more than one payload parameter, so the payload is ambiguous.");
                continue;
            }

            if (descriptor.PayloadType is { } payloadType && !IsSupportedPayloadType(payloadType))
            {
                Skip(options, descriptor, $"The payload type '{payloadType}' is a by-ref, pointer, ref struct or open generic type and cannot be bound as an operation input.");
                continue;
            }

            var name = options.NameFactory?.Invoke(descriptor) ?? DefaultName(descriptor.Topic);
            if (!usedNames.Add(name))
            {
                name = $"{name}-{OperationNaming.ToKebabCase(descriptor.ConsumerType.Name)}";
                if (!usedNames.Add(name))
                {
                    Skip(options, descriptor, $"Operation name '{name}' is already registered.");
                    continue;
                }
            }

            var metadata = new CapConsumerRegistrationMetadata(
                name,
                $"Runs the CAP consumer {descriptor.ConsumerType.Name}.{descriptor.Method.Name} for topic '{descriptor.Topic}' " +
                $"(group '{descriptor.Group ?? "default"}') directly with the given payload, bypassing the broker and storage. " +
                "The handler's side effects happen; callbacks are not published.",
                options.Category,
                options.SafetyLevel);
            options.Enrich?.Invoke(descriptor, metadata);
            if (options.SafetyLevel == AgentSafetyLevel.Dangerous && metadata.SafetyLevel != AgentSafetyLevel.Dangerous)
            {
                metadata.SafetyLevel = AgentSafetyLevel.Dangerous;
            }

            if (string.IsNullOrWhiteSpace(metadata.Name))
            {
                throw new InvalidOperationException($"Metadata enrichment produced an empty operation name for '{descriptor.ConsumerType.FullName}.{descriptor.Method.Name}'.");
            }

            if (!string.Equals(metadata.Name, name, StringComparison.Ordinal))
            {
                usedNames.Remove(name);
                if (!usedNames.Add(metadata.Name))
                {
                    Skip(options, descriptor, $"Operation name '{metadata.Name}' is already registered.");
                    continue;
                }
            }

            var implementation = descriptor.PayloadType is null
                ? CreateRunDelegate(consumer)
                : (Delegate)CreateTypedRunDelegateMethod.MakeGenericMethod(descriptor.PayloadType).Invoke(null, [consumer])!;

            builder.Add(metadata.Name, metadata.Description, implementation, operation =>
            {
                operation.Category = metadata.Category;
                operation.SafetyLevel = metadata.SafetyLevel;
                operation.Aliases.AddRange(metadata.Aliases);
                operation.Examples.AddRange(metadata.Examples);
            });

            options.DiscoveryReports.Add(new CapConsumerDiscoveryReport(
                descriptor.ConsumerType,
                descriptor.Method.Name,
                descriptor.Topic,
                CapConsumerDiscoveryDisposition.Registered,
                "The consumer was registered.",
                metadata.Name));
        }

        return builder;
    }

    /// <summary>
    /// Adds <c>list-cap-consumers</c> and <c>run-cap-consumer</c>, which resolve CAP's consumer selector from the invocation's
    /// service provider, so wildcard topics and consumers that reflection cannot find are covered.
    /// </summary>
    public static OperationCatalogBuilder AddCapConsumerRunnerOperations(
        this OperationCatalogBuilder builder,
        Action<CapConsumerRunnerOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        var options = new CapConsumerRunnerOptions();
        configure?.Invoke(options);

        builder.Add(
            options.ListOperationName,
            "Lists the CAP consumers (topic including CapOptions.TopicNamePrefix, group, handler and payload type) known to the application's CAP configuration.",
            (IServiceProvider services) => (IReadOnlyList<CapConsumerInfo>)GetSelector(services)
                .SelectCandidates()
                .Select(candidate => new CapConsumerInfo(
                    candidate.TopicName,
                    candidate.Attribute.Group,
                    candidate.ImplTypeInfo.FullName ?? candidate.ImplTypeInfo.Name,
                    candidate.MethodInfo.Name,
                    candidate.Parameters.Where(parameter => !parameter.IsFromCap && !typeof(CapHeader).IsAssignableFrom(parameter.ParameterType))
                        .Select(parameter => parameter.ParameterType.FullName ?? parameter.ParameterType.Name)
                        .FirstOrDefault()))
                .OrderBy(info => info.Topic, StringComparer.Ordinal)
                .ThenBy(info => info.Group, StringComparer.Ordinal)
                .ToArray(),
            operation => operation.Category = options.Category);

        builder.Add(
            options.RunOperationName,
            "Runs the CAP consumer that matches the given topic (wildcard subscriptions included; the CapOptions.TopicNamePrefix may be left out) directly with the given payload, " +
            "bypassing the broker and storage. The handler's side effects happen; callbacks are not published.",
            async (string topic, JsonElement? payload = null, Dictionary<string, string>? headers = null, string? group = null, IServiceProvider services = null!, CancellationToken cancellationToken = default) =>
            {
                var selector = GetSelector(services);
                var capOptions = services.GetService<IOptions<CapOptions>>()?.Value
                    ?? throw new OperationException(CapConsumerRunner.MissingCapMessage);
                var matches = FindMatches(selector, topic, group);
                if (matches.Length == 0
                    && !string.IsNullOrEmpty(capOptions.TopicNamePrefix)
                    && !topic.StartsWith(capOptions.TopicNamePrefix + ".", StringComparison.OrdinalIgnoreCase))
                {
                    var prefixedMatches = FindMatches(selector, capOptions.TopicNamePrefix + "." + topic, group);
                    if (prefixedMatches.Length > 0)
                    {
                        topic = capOptions.TopicNamePrefix + "." + topic;
                        matches = prefixedMatches;
                    }
                }

                if (matches.Length > 1)
                {
                    throw new OperationUsageException(
                        $"CAP topic '{topic}' is consumed in several groups ({string.Join(", ", matches.Select(entry => $"'{entry.Group}'"))}); pass the 'group' input to pick one.");
                }

                var descriptor = matches.Length == 1
                    ? matches[0].Match!
                    : throw new OperationUsageException($"No CAP consumer matches topic '{topic}'" + (group is null ? "." : $" in group '{group}'."));
                var value = payload is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } element
                    ? CapConsumerRunner.ToMessageValue(services, capOptions, element, typeof(JsonElement))
                    : null;
                return await CapConsumerRunner.RunAsync(services, descriptor, topic, value, headers, cancellationToken).ConfigureAwait(false);
            },
            operation =>
            {
                operation.Category = options.Category;
                operation.SafetyLevel = options.RunSafetyLevel;
            });

        return builder;
    }

    private static (string Group, ConsumerExecutorDescriptor? Match)[] FindMatches(IConsumerServiceSelector selector, string topic, string? group) =>
        selector.SelectCandidates()
            .Where(candidate => group is null || string.Equals(candidate.Attribute.Group, group, StringComparison.OrdinalIgnoreCase))
            .GroupBy(candidate => candidate.Attribute.Group, StringComparer.OrdinalIgnoreCase)
            .Select(groupCandidates => (Group: groupCandidates.Key, Match: selector.SelectBestCandidate(topic, groupCandidates.ToList())))
            .Where(entry => entry.Match is not null)
            .ToArray();

    private static IConsumerServiceSelector GetSelector(IServiceProvider services) =>
        services.GetService<IConsumerServiceSelector>()
        ?? throw new OperationException(CapConsumerRunner.MissingCapMessage);

    private static bool IsSupportedPayloadType(Type type) =>
        !type.IsByRef && !type.IsPointer && !type.IsFunctionPointer && !type.IsByRefLike && !type.ContainsGenericParameters;

    private static string DefaultName(string topic) =>
        "run-cap-consumer-" + OperationNaming.ToKebabCase(topic.Replace('.', '-'));

    private static void Skip(CapConsumerRegistrationOptions options, CapConsumerDescriptor descriptor, string message)
    {
        if (options.StrictValidation)
        {
            throw new InvalidOperationException($"{descriptor.ConsumerType.FullName}.{descriptor.Method.Name}: {message}");
        }

        options.DiscoveryReports.Add(new CapConsumerDiscoveryReport(
            descriptor.ConsumerType,
            descriptor.Method.Name,
            descriptor.Topic,
            CapConsumerDiscoveryDisposition.Skipped,
            message,
            null));
    }

    private static Delegate CreateRunDelegate(CapDiscoveredConsumer consumer) =>
        (Dictionary<string, string>? headers = null, IServiceProvider services = null!, CancellationToken cancellationToken = default) =>
            CapConsumerRunner.RunDiscoveredAsync(services, consumer, typeof(object), null, headers, cancellationToken);

    private static Delegate CreateTypedRunDelegate<TPayload>(CapDiscoveredConsumer consumer) =>
        (TPayload payload, Dictionary<string, string>? headers = null, IServiceProvider services = null!, CancellationToken cancellationToken = default) =>
        {
            if (payload is null)
            {
                throw new OperationUsageException($"The 'payload' input is required: pass the {consumer.Descriptor.PayloadType!.Name} the handler receives as {{\"payload\": {{...}}}}.");
            }

            return CapConsumerRunner.RunDiscoveredAsync(services, consumer, typeof(TPayload), payload, headers, cancellationToken);
        };
}