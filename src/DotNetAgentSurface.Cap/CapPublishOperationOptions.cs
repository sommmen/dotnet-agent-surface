using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Cap;

/// <summary>Configures the CAP publish operation.</summary>
public sealed class CapPublishOperationOptions
{
    /// <summary>Gets or sets the operation name.</summary>
    public string OperationName { get; set; } = "publish-cap-message";

    /// <summary>Gets or sets the category assigned to the operation.</summary>
    public string? Category { get; set; } = "CAP";

    /// <summary>Gets or sets the safety level of the operation. Publishing has external side effects, so it defaults to <see cref="AgentSafetyLevel.Confirm"/>.</summary>
    public AgentSafetyLevel SafetyLevel { get; set; } = AgentSafetyLevel.Confirm;

    /// <summary>Gets or sets an optional allow-list. A topic for which it returns <see langword="false"/> is rejected before anything is published.</summary>
    public Func<string, bool>? AllowedTopics { get; set; }

    /// <summary>
    /// Gets or sets how long the operation waits for the publisher runtime (<c>AddAgentSurfaceCapPublisher</c>) to
    /// confirm the send. When it elapses the operation fails with "stored, not confirmed sent" (or with the stored
    /// failure, when CAP already marked the row failed). Defaults to 10 seconds.
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>The outcome of publishing a CAP message.</summary>
/// <param name="Name">The topic the message was published to, as given by the caller (before any CAP topic prefix).</param>
/// <param name="Topic">The topic the message was stored and sent under, including <c>CapOptions.TopicNamePrefix</c>.</param>
/// <param name="MessageId">The CAP message id, read back from the message headers.</param>
/// <param name="Status">
/// <see cref="CapPublishStatus.Sent"/> once the transport confirmed the send, <see cref="CapPublishStatus.Scheduled"/>
/// for a delayed message, or <see cref="CapPublishStatus.Stored"/> when CAP runs without the publisher runtime and its
/// own bootstrapper sends the message in the background. A failed, unconfirmed or skipped send fails the operation instead.
/// </param>
/// <param name="Error">Why the message is not sent, when known; otherwise <see langword="null"/>.</param>
/// <param name="DelayedUntil">When the message becomes due, for a delayed message; otherwise <see langword="null"/>.</param>
public sealed record CapPublishResult(
    string Name,
    string Topic,
    string? MessageId,
    CapPublishStatus Status,
    string? Error = null,
    DateTimeOffset? DelayedUntil = null);