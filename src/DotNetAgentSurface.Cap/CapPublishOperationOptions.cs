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
}

/// <summary>The outcome of publishing a CAP message.</summary>
/// <param name="Name">The topic the message was published to, as given by the caller (before any CAP topic prefix).</param>
/// <param name="MessageId">The CAP message id, read back from the message headers.</param>
/// <param name="DelayedUntil">When the message becomes due, for a delayed message; otherwise <see langword="null"/>.</param>
public sealed record CapPublishResult(string Name, string? MessageId, DateTimeOffset? DelayedUntil);
