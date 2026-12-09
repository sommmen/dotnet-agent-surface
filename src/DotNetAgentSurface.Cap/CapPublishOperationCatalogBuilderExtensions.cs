using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Cap;

/// <summary>Registers the operation that publishes a message through CAP.</summary>
public static class CapPublishOperationCatalogBuilderExtensions
{
    /// <summary>
    /// Adds an operation that publishes a message through the <see cref="ICapPublisher"/> resolved from the
    /// invocation's service provider when the operation runs, so building the catalog needs no CAP container.
    /// </summary>
    public static OperationCatalogBuilder AddCapPublishOperation(
        this OperationCatalogBuilder builder,
        Action<CapPublishOperationOptions>? configure = null) =>
        Register(builder, null, configure);

    /// <summary>Adds an operation that publishes a message through the given <paramref name="publisher"/>.</summary>
    public static OperationCatalogBuilder AddCapPublishOperation(
        this OperationCatalogBuilder builder,
        ICapPublisher publisher,
        Action<CapPublishOperationOptions>? configure = null)
    {
        if (publisher is null)
        {
            throw new ArgumentNullException(nameof(publisher));
        }

        return Register(builder, publisher, configure);
    }

    private static OperationCatalogBuilder Register(
        OperationCatalogBuilder builder,
        ICapPublisher? publisher,
        Action<CapPublishOperationOptions>? configure)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        var options = new CapPublishOperationOptions();
        configure?.Invoke(options);

        builder.Add(
            options.OperationName,
            "Publishes a message to the given CAP topic through the configured CAP transport and outbox storage. " +
            "The payload is any JSON value; headers, a callback name and a delay in seconds are optional.",
            async (string name, JsonElement? payload = null, Dictionary<string, string>? headers = null, string? callbackName = null, int? delaySeconds = null, IServiceProvider services = null!, CancellationToken cancellationToken = default) =>
            {
                if (options.AllowedTopics is not null && !options.AllowedTopics(name))
                {
                    throw new OperationUsageException($"Publishing to topic '{name}' is not allowed.");
                }

                var target = publisher
                    ?? services.GetService<ICapPublisher>()
                    ?? throw new OperationException("ICapPublisher is not registered; call services.AddCap(...) before publishing.");

                var messageHeaders = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (headers is not null)
                {
                    foreach (var header in headers)
                    {
                        if (header.Key.StartsWith("cap-", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new OperationUsageException($"Header '{header.Key}' is reserved by CAP; use the callbackName and delaySeconds inputs instead.");
                        }

                        messageHeaders[header.Key] = header.Value;
                    }
                }

                if (!string.IsNullOrEmpty(callbackName))
                {
                    messageHeaders[Headers.CallbackName] = callbackName;
                }

                if (delaySeconds is < 0)
                {
                    throw new OperationUsageException("delaySeconds must not be negative.");
                }

                DateTimeOffset? delayedUntil = null;
                if (delaySeconds is > 0)
                {
                    var delay = TimeSpan.FromSeconds(delaySeconds.Value);
                    delayedUntil = DateTimeOffset.UtcNow + delay;
                    await target.PublishDelayAsync(delay, name, payload, messageHeaders, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await target.PublishAsync(name, payload, messageHeaders, cancellationToken).ConfigureAwait(false);
                }

                messageHeaders.TryGetValue(Headers.MessageId, out var messageId);
                return new CapPublishResult(name, messageId, delayedUntil);
            },
            operation =>
            {
                operation.Category = options.Category;
                operation.SafetyLevel = options.SafetyLevel;
            });

        return builder;
    }
}
