using System.Globalization;
using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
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

                var tracker = services?.GetService<ICapPublishOutcomeTracker>();
                if (tracker is { IsEnabled: false })
                {
                    throw new OperationException($"The CAP publisher is disabled: {tracker.DisabledReason ?? "no reason given"}. Nothing was published.");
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
                var topic = messageHeaders.TryGetValue(Headers.MessageName, out var prefixed) && !string.IsNullOrEmpty(prefixed) ? prefixed : name;
                return await ConfirmAsync(options, services, tracker, name, topic, messageId, delayedUntil, cancellationToken).ConfigureAwait(false);
            },
            operation =>
            {
                operation.Category = options.Category;
                operation.SafetyLevel = options.SafetyLevel;
            });

        return builder;
    }

    private static async Task<CapPublishResult> ConfirmAsync(
        CapPublishOperationOptions options,
        IServiceProvider? services,
        ICapPublishOutcomeTracker? tracker,
        string name,
        string topic,
        string? messageId,
        DateTimeOffset? delayedUntil,
        CancellationToken cancellationToken)
    {
        var unconfirmedStatus = delayedUntil is null ? CapPublishStatus.Stored : CapPublishStatus.Scheduled;
        if (tracker is null)
        {
            if (services?.GetService<IBootstrapper>() is { IsStarted: false })
            {
                if (string.IsNullOrEmpty(messageId))
                {
                    return new CapPublishResult(
                        name,
                        topic,
                        messageId,
                        unconfirmedStatus,
                        "CAP is not started in this process and the publisher reported no message id; nothing here will send it. " +
                        "Register services.AddAgentSurfaceCapPublisher() after services.AddCap(...) to send it now.",
                        delayedUntil);
                }

                var (verified, stored) = await ReadStoredAsync(services, messageId).ConfigureAwait(false);
                if (stored is not null || !verified)
                {
                    throw new OperationException(
                        $"CAP message {messageId} to '{topic}' " +
                        (stored is not null ? "was stored, not confirmed sent: " : "may be stored but could not be verified, and was not confirmed sent: ") +
                        "CAP is not started in this process. " +
                        "Register services.AddAgentSurfaceCapPublisher() after services.AddCap(...) to send it now.");
                }

                return new CapPublishResult(
                    name,
                    topic,
                    messageId,
                    unconfirmedStatus,
                    "CAP is not started in this process and no stored message was found; nothing here will send it. " +
                    "Register services.AddAgentSurfaceCapPublisher() after services.AddCap(...) to send it now.",
                    delayedUntil);
            }

            return new CapPublishResult(name, topic, messageId, unconfirmedStatus, DelayedUntil: delayedUntil);
        }

        if (string.IsNullOrEmpty(messageId))
        {
            return new CapPublishResult(name, topic, messageId, unconfirmedStatus, DelayedUntil: delayedUntil);
        }

        var outcome = await tracker.WaitForOutcomeAsync(messageId, options.SendTimeout, cancellationToken).ConfigureAwait(false);
        switch (outcome?.Status)
        {
            case CapPublishStatus.Sent:
                return new CapPublishResult(name, topic, messageId, CapPublishStatus.Sent);
            case CapPublishStatus.Scheduled:
                return new CapPublishResult(name, topic, messageId, CapPublishStatus.Scheduled, DelayedUntil: outcome.DelayedUntil ?? delayedUntil);
            case CapPublishStatus.Failed:
                throw Failed(messageId, topic, outcome.Error);
            case CapPublishStatus.Skipped:
                throw new OperationException($"CAP message {messageId} to '{topic}' was stored, not sent: {outcome.Error ?? "the CAP publisher is disabled"}.");
        }

        if (await ReadStoredFailureAsync(services, messageId).ConfigureAwait(false) is { } storedError)
        {
            throw Failed(messageId, topic, storedError);
        }

        throw new OperationException(
            $"CAP message {messageId} to '{topic}' was stored, not confirmed sent within {options.SendTimeout.TotalSeconds:0.###}s. " +
            "A CAP instance with a retry processor may still send it.");
    }

    private static OperationException Failed(string messageId, string topic, string? error) =>
        new($"CAP message {messageId} to '{topic}' failed: {error ?? "the send failed"}");

    private static async Task<(bool Verified, MediumMessage? Message)> ReadStoredAsync(IServiceProvider? services, string? messageId)
    {
        if (services?.GetService<IDataStorage>() is not { } storage || !long.TryParse(messageId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return (true, null);
        }

        try
        {
            var message = await storage.GetMonitoringApi().GetPublishedMessageAsync(id).ConfigureAwait(false);
            return (message is not null, message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, null);
        }
    }

    // CAP retries a failed send inline before reporting it, so the row can already say Failed while SendTimeout elapses.
    private static async Task<string?> ReadStoredFailureAsync(IServiceProvider? services, string messageId)
    {
        var (_, stored) = await ReadStoredAsync(services, messageId).ConfigureAwait(false);
        if (stored?.Origin is not { } origin || !origin.HasException())
        {
            return null;
        }

        var exception = origin.Headers[Headers.Exception];
        var separator = exception?.IndexOf("-->", StringComparison.Ordinal) ?? -1;
        return CapPublishOutcomeTracker.FirstLine(separator >= 0 ? exception![(separator + 3)..] : exception);
    }
}
