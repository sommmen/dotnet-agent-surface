namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// One <see cref="Microsoft.Extensions.Logging.ILogger"/> entry captured while a workflow test ran.
/// </summary>
/// <param name="Timestamp">When the entry was logged.</param>
/// <param name="Level">The log level name, for example <c>Information</c>.</param>
/// <param name="Category">The logger category, usually the full name of the logging type.</param>
/// <param name="Message">The formatted message, followed on a new line by the logged exception when there is one.</param>
/// <remarks>
/// Kept to four scalar fields: the CLI's default projection of a list shows at most four columns.
/// </remarks>
public sealed record HangfireWorkflowTranscriptEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message)
{
    /// <summary>Formats the entry as one transcript line.</summary>
    public override string ToString() => $"{Timestamp:O} {Level} {Category}: {Message}";
}
