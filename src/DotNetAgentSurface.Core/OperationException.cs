namespace DotNetAgentSurface.Core;

/// <summary>
/// An operation failure whose message is written for the caller. Adapters surface <see cref="Exception.Message"/>
/// verbatim, including newlines, instead of redacting or normalizing it. Throw it only with text that is safe to
/// show to an agent or user; any other exception type may be redacted by an adapter.
/// </summary>
public class OperationException : Exception
{
    /// <summary>Initializes a new instance with a caller-safe <paramref name="message"/>.</summary>
    public OperationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with a caller-safe <paramref name="message"/> and an inner exception that is never shown to callers.</summary>
    public OperationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// An <see cref="OperationException"/> an operation throws when the caller's input is wrong in a way the CLI should report as
/// a usage error (exit code 2) rather than an operation failure (exit code 1), for example a path that matches no route. The
/// message is shown verbatim, including newlines; MCP reports it like any other <see cref="OperationException"/>.
/// </summary>
public class OperationUsageException : OperationException
{
    /// <summary>Initializes a new instance with a caller-safe <paramref name="message"/>.</summary>
    public OperationUsageException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with a caller-safe <paramref name="message"/> and an inner exception that is never shown to callers.</summary>
    public OperationUsageException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
