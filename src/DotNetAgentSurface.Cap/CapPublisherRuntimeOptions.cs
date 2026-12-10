using System.Text.Json.Serialization;

namespace DotNetAgentSurface.Cap;

/// <summary>Configures the publisher-only CAP runtime registered by <c>AddAgentSurfaceCapPublisher</c>.</summary>
public sealed class CapPublisherRuntimeOptions
{
    /// <summary>
    /// Gets or sets whether the runtime publishes. When <see langword="false"/>, publishes through
    /// <see cref="DotNetCore.CAP.ICapPublisher"/> are neither stored nor sent (so no other CAP instance on the same
    /// storage can send them later) and each is reported as <see cref="CapPublishStatus.Skipped"/> with
    /// <see cref="DisabledReason"/>; nothing throws. Defaults to <see langword="true"/>.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the reason reported on every skipped enqueue while <see cref="Enabled"/> is <see langword="false"/>.</summary>
    public string? DisabledReason { get; set; }

    /// <summary>
    /// Gets or sets an optional broker endpoint probed with a TCP connect before the first publish. When it cannot be
    /// reached within <see cref="ProbeTimeout"/>, the runtime behaves as disabled for the rest of the process: nothing
    /// is stored or sent, and every publish is reported as <see cref="CapPublishStatus.Skipped"/> with the probe failure
    /// (or <see cref="DisabledReason"/> when set). <see langword="null"/> (the default) skips the probe.
    /// </summary>
    public System.Net.EndPoint? ProbeEndpoint { get; set; }

    /// <summary>
    /// Gets or sets an optional deeper probe, for example an AMQP handshake with credentials and virtual host, run after
    /// <see cref="ProbeEndpoint"/> succeeds (or alone when no endpoint is set) and before the first publish. It returns
    /// <see langword="null"/> when the broker is usable, or a one-line reason that must not contain credentials. A failure,
    /// an exception or a timeout disables the runtime exactly like an unreachable <see cref="ProbeEndpoint"/>. The
    /// <c>DotNetAgentSurface.Cap.RabbitMq</c> package provides one for RabbitMQ.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? ProbeAsync { get; set; }

    /// <summary>Gets or sets how long the whole probe (<see cref="ProbeEndpoint"/> and <see cref="ProbeAsync"/>) may take. Defaults to 2 seconds.</summary>
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets how long the runtime waits for in-flight sends, both after each operation (before its side-effect
    /// report is attached) and once more when the host is disposed. A send still unconfirmed by then is abandoned and
    /// reported as pending. Defaults to 5 seconds.
    /// </summary>
    public TimeSpan FlushTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>The observed state of a CAP message published through the publisher runtime.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CapPublishStatus>))]
public enum CapPublishStatus
{
    /// <summary>The transport confirmed the send.</summary>
    Sent,

    /// <summary>The send failed; the stored row is marked failed.</summary>
    Failed,

    /// <summary>The message is stored but was not (yet) confirmed sent: a rolled-back or uncommitted transaction, or a send that did not finish in time.</summary>
    Stored,

    /// <summary>The message is stored and scheduled to be sent at a later time.</summary>
    Scheduled,

    /// <summary>The runtime is disabled, so the message was neither stored nor sent.</summary>
    Skipped,
}

/// <summary>One CAP message published during an operation, or during the process lifetime.</summary>
/// <param name="MessageId">The CAP message id.</param>
/// <param name="Topic">The topic the message was published to, including <c>CapOptions.TopicNamePrefix</c>.</param>
/// <param name="Status">The observed state of the message.</param>
/// <param name="Error">The first line of the failure, or why the message is pending; otherwise <see langword="null"/>.</param>
/// <param name="DelayedUntil">When a scheduled message becomes due; otherwise <see langword="null"/>.</param>
public sealed record CapPublishedEvent(
    string MessageId,
    string Topic,
    CapPublishStatus Status,
    string? Error = null,
    DateTimeOffset? DelayedUntil = null);

/// <summary>The CAP messages an operation published, grouped by outcome.</summary>
/// <param name="Published">Messages that were sent or scheduled.</param>
/// <param name="Failed">Messages whose send failed.</param>
/// <param name="Pending">Messages that are stored but not sent: uncommitted, unconfirmed or skipped.</param>
public sealed record CapPublishEvents(
    IReadOnlyList<CapPublishedEvent> Published,
    IReadOnlyList<CapPublishedEvent> Failed,
    IReadOnlyList<CapPublishedEvent> Pending);

/// <summary>Tracks the outcome of the CAP messages sent by the publisher runtime.</summary>
public interface ICapPublishOutcomeTracker
{
    /// <summary>Gets whether the runtime sends stored messages.</summary>
    bool IsEnabled { get; }

    /// <summary>Gets the reason reported for skipped messages while the runtime is disabled.</summary>
    string? DisabledReason { get; }

    /// <summary>Returns the messages published recently in this process, grouped by outcome.</summary>
    CapPublishEvents Snapshot();

    /// <summary>
    /// Waits for the outcome of one message: <see cref="CapPublishStatus.Sent"/>, <see cref="CapPublishStatus.Failed"/>,
    /// <see cref="CapPublishStatus.Scheduled"/> or <see cref="CapPublishStatus.Skipped"/>. Returns <see langword="null"/>
    /// when the message is unknown or no outcome arrives within <paramref name="timeout"/>.
    /// </summary>
    Task<CapPublishedEvent?> WaitForOutcomeAsync(string messageId, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for in-flight sends, never longer than <paramref name="timeout"/>, and returns <see cref="Snapshot"/>. A send
    /// still unconfirmed by then is reported as pending; a hung transport is abandoned, not awaited.
    /// </summary>
    Task<CapPublishEvents> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

