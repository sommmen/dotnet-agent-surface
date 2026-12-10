namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// The final state of one Hangfire.Console progress bar a workflow-test job wrote.
/// </summary>
/// <param name="Name">The bar's name, or <c>bar-&lt;id&gt;</c> when the job did not name it.</param>
/// <param name="Value">The last percentage the job set, from 0 to 100.</param>
/// <param name="Updates">How many times the value was set. Hangfire.Console ignores a set to the value the bar already has.</param>
/// <remarks>
/// Kept to three scalar fields so the CLI's default projection of a list shows it as a small table. Hangfire.Console
/// stores only a percentage per update, so current and total counts are not available, and intermediate values are not kept.
/// </remarks>
public sealed record HangfireWorkflowProgressEntry(
    string Name,
    double Value,
    int Updates);
