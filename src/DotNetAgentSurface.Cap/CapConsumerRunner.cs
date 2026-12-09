using System.Globalization;
using System.Reflection;
using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Cap;

internal static class CapConsumerRunner
{
    public const string MissingCapMessage = "CAP is not registered in the service provider; call services.AddCap(...) before running a consumer.";

    public static async Task<CapConsumerRunResult> RunAsync(
        IServiceProvider services,
        ConsumerExecutorDescriptor descriptor,
        string topic,
        object? payload,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        var invoker = services.GetService<ISubscribeInvoker>()
            ?? throw new OperationException(MissingCapMessage);

        var group = descriptor.Attribute.Group;
        var messageHeaders = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (headers is not null)
        {
            foreach (var header in headers)
            {
                messageHeaders[header.Key] = header.Value;
            }
        }

        if (!messageHeaders.TryGetValue(Headers.MessageId, out var messageId) || string.IsNullOrEmpty(messageId))
        {
            messageId = "agent-" + Guid.NewGuid().ToString("N");
            messageHeaders[Headers.MessageId] = messageId;
        }

        messageHeaders[Headers.MessageName] = topic;
        messageHeaders[Headers.Group] = group;
        messageHeaders.TryAdd(Headers.SentTime, DateTimeOffset.Now.ToString(CultureInfo.InvariantCulture));
        messageHeaders.TryAdd(Headers.CorrelationId, messageId);
        messageHeaders.TryAdd(Headers.CorrelationSequence, "0");

        var message = new Message(messageHeaders, payload);
        var medium = new MediumMessage { DbId = messageId, Origin = message, Added = DateTime.Now };
        var executed = await invoker.InvokeAsync(new ConsumerContext(descriptor, medium), cancellationToken).ConfigureAwait(false);

        return new CapConsumerRunResult(
            topic,
            group,
            executed.MessageId,
            executed.Result,
            executed.CallbackName,
            executed.CallbackHeader is null ? null : new Dictionary<string, string?>(executed.CallbackHeader));
    }

    public static async Task<CapConsumerRunResult> RunDiscoveredAsync(
        IServiceProvider services,
        CapDiscoveredConsumer consumer,
        Type payloadType,
        object? payload,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        var capOptions = services.GetService<IOptions<CapOptions>>()?.Value
            ?? throw new OperationException(MissingCapMessage);

        var descriptor = BuildDescriptor(consumer, capOptions);
        var value = ToMessageValue(services, capOptions, payload, payloadType);
        return await RunAsync(services, descriptor, descriptor.TopicName, value, headers, cancellationToken).ConfigureAwait(false);
    }

    public static object? ToMessageValue(IServiceProvider services, CapOptions capOptions, object? payload, Type payloadType)
    {
        if (payload is null)
        {
            return null;
        }

        var element = payload is JsonElement json
            ? json
            : JsonSerializer.SerializeToElement(payload, payloadType, capOptions.JsonSerializerOptions);
        var serializer = services.GetService<ISerializer>();
        return serializer is null || serializer.IsJsonType(element) ? element : payload;
    }

    public static ConsumerExecutorDescriptor BuildDescriptor(CapDiscoveredConsumer consumer, CapOptions capOptions)
    {
        var type = consumer.Descriptor.ConsumerType;
        var attribute = new CapSubscribeAttribute(consumer.Attribute.Name, consumer.Attribute.IsPartial)
        {
            Group = consumer.Attribute.Group,
            GroupConcurrent = consumer.Attribute.GroupConcurrent,
        };
        SetGroup(attribute, capOptions);

        return new ConsumerExecutorDescriptor
        {
            Attribute = attribute,
            ClassAttribute = consumer.ClassAttribute,
            MethodInfo = consumer.Descriptor.Method,
            ImplTypeInfo = type.GetTypeInfo(),
            ServiceTypeInfo = typeof(ICapSubscribe).IsAssignableFrom(type) ? typeof(ICapSubscribe).GetTypeInfo() : null,
            Parameters = CapConsumerDiscovery.BuildParameters(consumer.Descriptor.Method),
            TopicNamePrefix = capOptions.TopicNamePrefix,
        };
    }

    private static void SetGroup(TopicAttribute attribute, CapOptions capOptions)
    {
        var prefix = string.IsNullOrEmpty(capOptions.GroupNamePrefix) ? string.Empty : capOptions.GroupNamePrefix + ".";
        attribute.Group = attribute.Group is null && attribute.GroupConcurrent > 0
            ? $"{prefix}{attribute.Name}.{capOptions.Version}"
            : $"{prefix}{attribute.Group ?? capOptions.DefaultGroupName}.{capOptions.Version}";
    }
}
