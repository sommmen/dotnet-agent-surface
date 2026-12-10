using System.Text.Json.Serialization;

namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// The captured outcome of a direct Hangfire workflow test.
/// </summary>
/// <remarks>
/// <see cref="Transcript"/> is the last member and a list of entries, so the CLI's TOON output shows it as a table with one
/// row per log entry, and JSON output as an array. Use <see cref="TranscriptText"/> for the plain-text form.
/// <see cref="Progress"/> precedes it and is filled only when the host references Hangfire.Console; it is empty otherwise.
/// </remarks>
[method: JsonConstructor]
public sealed record HangfireWorkflowTestResult(
    string Job,
    HangfireWorkflowTestStatus Status,
    TimeSpan Elapsed,
    string? ArtifactPath,
    string? Error,
    IReadOnlyList<HangfireWorkflowProgressEntry> Progress,
    IReadOnlyList<HangfireWorkflowTranscriptEntry> Transcript)
{
    /// <summary>Initializes a result with no progress entries, matching the shape before <see cref="Progress"/> existed.</summary>
    public HangfireWorkflowTestResult(
        string job,
        HangfireWorkflowTestStatus status,
        TimeSpan elapsed,
        string? artifactPath,
        string? error,
        IReadOnlyList<HangfireWorkflowTranscriptEntry> transcript)
        : this(job, status, elapsed, artifactPath, error, [], transcript)
    {
    }

    /// <summary>Gets the transcript as text, one entry per line, as written to the artifact file.</summary>
    [JsonIgnore]
    public string TranscriptText =>
        string.Concat(Transcript.Select(static entry => entry + Environment.NewLine));
}

/// <summary>
/// Describes how a direct Hangfire workflow test ended.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HangfireWorkflowTestStatus
{
    Succeeded,
    Failed,
    TimedOut,
    Cancelled,
}
