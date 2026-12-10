using System.Globalization;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// Thrown by a workflow-test operation registered with <see cref="HangfireWorkflowTestRegistrationOptions.FailOnUnsuccessful"/>
/// when the job does not succeed. The message carries the status, elapsed time, error and transcript and is shown
/// verbatim by the adapters, so the CLI writes it to standard error and exits 1.
/// </summary>
public sealed class HangfireWorkflowTestFailedException : OperationException
{
    /// <summary>Initializes a new instance for an unsuccessful <paramref name="result"/>.</summary>
    public HangfireWorkflowTestFailedException(HangfireWorkflowTestResult result)
        : base(Format(result ?? throw new ArgumentNullException(nameof(result))))
    {
        Result = result;
    }

    /// <summary>Gets the captured outcome of the run.</summary>
    public HangfireWorkflowTestResult Result { get; }

    private static string Format(HangfireWorkflowTestResult result)
    {
        var lines = new List<string>
        {
            $"job: {result.Job}",
            $"status: {result.Status}",
            $"elapsed: {result.Elapsed}",
        };
        if (result.ArtifactPath is not null)
        {
            lines.Add($"artifact: {result.ArtifactPath}");
        }

        lines.Add("error:");
        lines.Add(result.Error ?? "(none)");
        if (result.Progress.Count > 0)
        {
            lines.Add("progress:");
            lines.AddRange(result.Progress.Select(static entry => $"{entry.Name}: {entry.Value.ToString(CultureInfo.InvariantCulture)} ({entry.Updates} updates)"));
        }

        lines.Add("transcript:");
        lines.Add(result.Transcript.Count == 0 ? "(empty)" : result.TranscriptText.TrimEnd());
        return string.Join(Environment.NewLine, lines);
    }
}
