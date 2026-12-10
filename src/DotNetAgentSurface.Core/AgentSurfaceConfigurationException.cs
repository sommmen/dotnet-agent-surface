namespace DotNetAgentSurface.Core;

/// <summary>
/// A host or catalog is configured wrongly, for example an invalid endpoint or an operation registered without anything
/// to call. The message is written for the person running the tool and is shown verbatim. Hosts that run operations
/// (such as <c>AgentSurfaceCliHost</c>) report it as a usage error (exit code 2) with that one line instead of a crash.
/// </summary>
/// <remarks>It derives from <see cref="ArgumentException"/> so code that already catches that type keeps working.</remarks>
public class AgentSurfaceConfigurationException : ArgumentException
{
    /// <summary>Initializes a new instance with a message that is safe to show to the caller.</summary>
    public AgentSurfaceConfigurationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with a message that is safe to show to the caller and an inner exception that is never shown.</summary>
    public AgentSurfaceConfigurationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

