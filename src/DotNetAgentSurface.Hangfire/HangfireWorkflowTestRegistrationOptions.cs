using System.Reflection;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// Configures direct, local execution of discovered Hangfire jobs for workflow testing.
/// </summary>
public sealed class HangfireWorkflowTestRegistrationOptions
{
    /// <summary>
    /// Gets or sets the operation category. Defaults to <c>Hangfire workflow tests</c>.
    /// </summary>
    public string Category { get; set; } = "Hangfire workflow tests";

    /// <summary>
    /// Gets or sets the safety level of generated operations. Defaults to <see cref="AgentSafetyLevel.Confirm"/>.
    /// </summary>
    public AgentSafetyLevel SafetyLevel { get; set; } = AgentSafetyLevel.Confirm;

    /// <summary>
    /// Gets or sets the maximum execution time for one workflow test. Defaults to five minutes.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets the directory where captured transcripts are persisted. When <see langword="null"/>, transcripts are returned but not written to disk.
    /// </summary>
    public string? ArtifactDirectory { get; set; }

    /// <summary>
    /// Gets or sets a function that determines each generated operation name.
    /// </summary>
    public Func<Type, string>? NameFactory { get; set; }

    /// <summary>
    /// Gets or sets a function that returns the description of a job type's operation, for example
    /// <see cref="XmlOperationDocumentationSource.GetSummary"/>. A <see langword="null"/> or blank result keeps the default
    /// <c>Runs {type} directly and captures its log transcript.</c> text.
    /// </summary>
    public Func<Type, string?>? DescriptionFactory { get; set; }

    /// <summary>
    /// Gets or sets a function that selects a job execution method. The selected method may have any name; it must be a
    /// public instance method returning <see cref="Task"/> or <see cref="ValueTask"/> whose parameters are a
    /// <see cref="CancellationToken"/> and at most one options parameter, in either order, for example
    /// <c>Run(CancellationToken, TOptions?)</c>. Without a selector, only <c>Execute</c>/<c>ExecuteAsync</c> methods are considered.
    /// </summary>
    public Func<Type, MethodInfo?>? MethodSelector { get; set; }

    /// <summary>
    /// Gets or sets the name of the Hangfire.Console assembly whose console context is installed on the synthesized
    /// <c>PerformContext</c>, for example <c>IdentityStream.Hangfire.Console</c>. When <see langword="null"/>, the console
    /// assembly referenced by the job type or one of its base types' assemblies is used, preferring
    /// <c>IdentityStream.Hangfire.Console</c> over <c>Hangfire.Console</c>, and otherwise the first of those two that can be loaded.
    /// The context must come from the assembly the job is compiled against, or every console call from the job throws.
    /// </summary>
    public string? ConsoleAssemblyName { get; set; }

    /// <summary>
    /// Gets or sets a predicate that excludes a discovered job type.
    /// </summary>
    public Func<Type, bool>? Exclude { get; set; }

    /// <summary>
    /// Gets or sets whether the members of a job's options type are exposed as individual inputs (<c>--store-id</c>,
    /// <c>--dry-run</c>) instead of one JSON-valued <c>--workflow-options</c> input. A member is required when it is
    /// non-nullable and has no default value. Applies to every workflow-test registration method. Defaults to <see langword="false"/>;
    /// <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterDerivedWorkflowTests"/> sets it to <see langword="true"/>
    /// before invoking its configure callback.
    /// </summary>
    public bool ExpandOptions { get; set; }

    /// <summary>
    /// Gets or sets whether a run that does not end in <see cref="HangfireWorkflowTestStatus.Succeeded"/> fails the operation
    /// with a <see cref="HangfireWorkflowTestFailedException"/> carrying the status, error and transcript, so the CLI exits 1.
    /// When <see langword="false"/>, the run returns its <see cref="HangfireWorkflowTestResult"/> as a successful result.
    /// Defaults to <see langword="false"/>;
    /// <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterDerivedWorkflowTests"/> sets it to <see langword="true"/>
    /// before invoking its configure callback.
    /// </summary>
    public bool FailOnUnsuccessful { get; set; }

    /// <summary>
    /// Gets or sets whether discovery diagnostics should cause registration to fail. Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Only the type-scanning overloads that enumerate many candidate types — <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterAllOptionsJobs"/>
    /// and <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterAttributeWorkflowTests"/> — consult this
    /// property and populate <see cref="DiscoveryReports"/>/<see cref="Diagnostics"/>. The closed-generic overloads,
    /// <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterWorkflowTests{TJobBase}"/> and
    /// <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterWorkflowTests{TJobBase, TOptions}"/>, already
    /// know the exact base type being registered, so an invalid execution method is always an
    /// <see cref="InvalidOperationException"/> for those overloads regardless of this setting.
    /// </remarks>
    public bool StrictValidation { get; set; }

    /// <summary>
    /// Gets a first-class report for every skipped, warning, and registered discovery outcome.
    /// </summary>
    /// <remarks>
    /// Populated only by <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterAllOptionsJobs"/> and
    /// <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterAttributeWorkflowTests"/>; see
    /// <see cref="StrictValidation"/> for why the closed-generic overloads do not use it.
    /// </remarks>
    public ICollection<HangfireJobDiscoveryReport> DiscoveryReports { get; } = new List<HangfireJobDiscoveryReport>();

    /// <summary>
    /// Gets the legacy diagnostics produced while types are inspected.
    /// </summary>
    /// <remarks>
    /// Populated only by <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterAllOptionsJobs"/> and
    /// <see cref="HangfireWorkflowTestCatalogBuilderExtensions.RegisterAttributeWorkflowTests"/>; see
    /// <see cref="StrictValidation"/> for why the closed-generic overloads do not use it.
    /// </remarks>
    public ICollection<HangfireJobRegistrationDiagnostic> Diagnostics { get; } = new List<HangfireJobRegistrationDiagnostic>();
}
