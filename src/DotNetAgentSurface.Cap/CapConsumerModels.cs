using System.Reflection;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Cap;

/// <summary>
/// Configures reflection-based discovery and operation metadata for CAP consumers. This registration path is
/// unsupported in trimmed and NativeAOT applications.
/// </summary>
public sealed class CapConsumerRegistrationOptions
{
    /// <summary>Gets or sets the category assigned to discovered operations.</summary>
    public string? Category { get; set; } = "CAP consumers";

    /// <summary>Gets or sets the default safety level for discovered operations. Handlers have side effects, so it defaults to <see cref="AgentSafetyLevel.Confirm"/>.</summary>
    public AgentSafetyLevel SafetyLevel { get; set; } = AgentSafetyLevel.Confirm;

    /// <summary>Gets or sets whether public <c>*Controller</c> classes are scanned as well, as CAP does for the entry assembly.</summary>
    public bool IncludeControllers { get; set; }

    /// <summary>Gets or sets a factory for stable operation names.</summary>
    public Func<CapConsumerDescriptor, string>? NameFactory { get; set; }

    /// <summary>Gets or sets a synchronous, deterministic metadata enrichment callback.</summary>
    public Action<CapConsumerDescriptor, CapConsumerRegistrationMetadata>? Enrich { get; set; }

    /// <summary>Gets or sets a predicate that excludes a discovered consumer.</summary>
    public Func<CapConsumerDescriptor, bool>? Exclude { get; set; }

    /// <summary>Gets or sets whether a consumer that cannot be registered makes registration throw instead of being skipped.</summary>
    public bool StrictValidation { get; set; }

    /// <summary>Gets a report for every registered and skipped consumer.</summary>
    public ICollection<CapConsumerDiscoveryReport> DiscoveryReports { get; } = new List<CapConsumerDiscoveryReport>();
}

/// <summary>Configures the generic CAP consumer operations.</summary>
public sealed class CapConsumerRunnerOptions
{
    /// <summary>Gets or sets the name of the operation that lists consumers.</summary>
    public string ListOperationName { get; set; } = "list-cap-consumers";

    /// <summary>Gets or sets the name of the operation that runs a consumer by topic.</summary>
    public string RunOperationName { get; set; } = "run-cap-consumer";

    /// <summary>Gets or sets the category assigned to both operations.</summary>
    public string? Category { get; set; } = "CAP";

    /// <summary>Gets or sets the safety level of the run operation.</summary>
    public AgentSafetyLevel RunSafetyLevel { get; set; } = AgentSafetyLevel.Confirm;
}

/// <summary>A CAP consumer method discovered by reflection.</summary>
/// <param name="ConsumerType">The class declaring the subscriber method.</param>
/// <param name="Method">The subscriber method.</param>
/// <param name="Topic">The topic, with a class-level prefix applied for partial subscriptions and without <c>CapOptions.TopicNamePrefix</c>.</param>
/// <param name="Group">The group declared on the attribute, or <see langword="null"/> for CAP's default group.</param>
/// <param name="PayloadType">The type of the single payload parameter, or <see langword="null"/> when there is none or it is ambiguous.</param>
/// <param name="IsWildcard">Whether the topic contains a <c>*</c> or <c>#</c> wildcard.</param>
public sealed record CapConsumerDescriptor(
    Type ConsumerType,
    MethodInfo Method,
    string Topic,
    string? Group,
    Type? PayloadType,
    bool IsWildcard);

/// <summary>Mutable operation metadata supplied to consumer registration enrichment.</summary>
public sealed class CapConsumerRegistrationMetadata
{
    internal CapConsumerRegistrationMetadata(string name, string description, string? category, AgentSafetyLevel safetyLevel)
    {
        Name = name;
        Description = description;
        Category = category;
        SafetyLevel = safetyLevel;
    }

    /// <summary>Gets or sets the operation name.</summary>
    public string Name { get; set; }

    /// <summary>Gets or sets the operation description.</summary>
    public string Description { get; set; }

    /// <summary>Gets or sets the operation category.</summary>
    public string? Category { get; set; }

    /// <summary>Gets or sets the safety level. A <see cref="AgentSafetyLevel.Dangerous"/> default cannot be lowered.</summary>
    public AgentSafetyLevel SafetyLevel { get; set; }

    /// <summary>Gets the operation aliases.</summary>
    public IList<string> Aliases { get; } = new List<string>();

    /// <summary>Gets the operation examples.</summary>
    public IList<string> Examples { get; } = new List<string>();
}

/// <summary>Describes how discovery handled one consumer method.</summary>
/// <param name="ConsumerType">The class declaring the subscriber method.</param>
/// <param name="MethodName">The subscriber method name.</param>
/// <param name="Topic">The topic, when it could be determined.</param>
/// <param name="Disposition">Whether an operation was registered.</param>
/// <param name="Message">The reason, for a skipped consumer.</param>
/// <param name="OperationName">The registered operation name.</param>
public sealed record CapConsumerDiscoveryReport(
    Type ConsumerType,
    string? MethodName,
    string? Topic,
    CapConsumerDiscoveryDisposition Disposition,
    string Message,
    string? OperationName);

/// <summary>Identifies how discovery handled a consumer method.</summary>
public enum CapConsumerDiscoveryDisposition
{
    /// <summary>An operation was registered.</summary>
    Registered,

    /// <summary>No operation was registered.</summary>
    Skipped,
}

/// <summary>The outcome of running a CAP consumer directly.</summary>
/// <param name="Topic">The topic the consumer was run for, as CAP routes it (including <c>TopicNamePrefix</c>).</param>
/// <param name="Group">The CAP group of the consumer.</param>
/// <param name="MessageId">The synthetic message id.</param>
/// <param name="Result">The value returned by the handler.</param>
/// <param name="CallbackName">The callback name CAP would have published to, if any. The callback is never published.</param>
/// <param name="CallbackHeaders">The response headers the handler added, if any.</param>
public sealed record CapConsumerRunResult(
    string Topic,
    string Group,
    string MessageId,
    object? Result,
    string? CallbackName,
    IReadOnlyDictionary<string, string?>? CallbackHeaders);

/// <summary>A consumer known to CAP, as listed by the generic consumer operations.</summary>
/// <param name="Topic">The topic, including <c>TopicNamePrefix</c> and wildcards.</param>
/// <param name="Group">The CAP group.</param>
/// <param name="ConsumerType">The consumer class.</param>
/// <param name="Method">The subscriber method name.</param>
/// <param name="PayloadType">The payload type name, or <see langword="null"/> when the handler takes none.</param>
public sealed record CapConsumerInfo(string Topic, string Group, string ConsumerType, string Method, string? PayloadType);
