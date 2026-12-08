using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>
/// Configures <see cref="ApiExplorerHttpCommandExtensions.AddApiExplorerHttpCommands"/>. The properties it shares with
/// <see cref="AspNetCoreApiExplorerOptions"/> have the same names and meaning.
/// </summary>
public sealed class ApiExplorerHttpCommandOptions
{
    /// <summary>
    /// Gets or sets a callback that prepares every request before it is sent, for example to turn
    /// <see cref="OperationInvocationContext.Credential"/> into an <c>Authorization</c> header.
    /// </summary>
    public Func<HttpContext, OperationInvocationContext?, ValueTask>? ConfigureRequest { get; set; }

    /// <summary>Gets or sets a filter; routes for which it returns <see langword="false"/> are not matched, listed or described.</summary>
    public Func<ApiDescription, bool>? Include { get; set; }

    /// <summary>
    /// Gets or sets the safety level shown for each route by <c>routes</c> and <c>route</c>. Defaults to the HTTP verb. The
    /// level that gates a call is fixed per verb command: <c>get</c> is safe, <c>post</c>, <c>put</c> and <c>patch</c> need
    /// <c>--confirm</c>, and <c>delete</c> needs <c>--confirm --yes</c>.
    /// </summary>
    public Func<ApiDescription, AgentSafetyLevel>? SafetyLevel { get; set; }

    /// <summary>
    /// Gets or sets whether a non-2xx response fails the invocation (CLI exit code 1) with <c>HTTP &lt;code&gt; &lt;reason&gt;</c>,
    /// the response body and the <see cref="DescribeFailure"/> hint. Defaults to <see langword="true"/>.
    /// </summary>
    public bool FailOnErrorStatus { get; set; } = true;

    /// <summary>
    /// Gets or sets the directory that receives response bodies that are not text or JSON. Defaults to
    /// <c>dotnet-agent-surface/artifacts</c> under <see cref="Path.GetTempPath"/>.
    /// </summary>
    public string? ArtifactDirectory { get; set; }

    /// <summary>Gets or sets a callback that adds a caller-facing hint to a failed response, or returns <see langword="null"/> for none.</summary>
    public Func<AspNetCoreEndpointResponse, string?>? DescribeFailure { get; set; }

    /// <summary>Gets or sets the category of the commands, a whitespace-separated command path such as <c>http</c>. Defaults to <see langword="null"/>: the commands sit at the command-line root.</summary>
    public string? Category { get; set; }

    /// <summary>Gets the HTTP verbs that become commands, one per verb, named after the lower-case verb. Defaults to GET, POST, PUT, PATCH and DELETE.</summary>
    public IList<string> Verbs { get; } = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    /// <summary>
    /// Gets query keys that become their own flag on every verb command, for example <c>orderBy</c> becomes
    /// <c>--order-by</c>. The value is sent under the key exactly as listed here.
    /// </summary>
    public IList<string> QueryShortcuts { get; } = [];

    /// <summary>Gets or sets whether the <c>routes</c> and <c>route</c> commands are registered. Defaults to <see langword="true"/>.</summary>
    public bool IncludeRouteCommands { get; set; } = true;

    /// <summary>Gets or sets a callback that renames a command. It receives the default name (<c>get</c>, <c>post</c>, <c>routes</c>, <c>route</c>, ...).</summary>
    public Func<string, string>? CommandName { get; set; }

    /// <summary>
    /// Gets or sets the example shown in the <c>--path</c> help of the verb commands, after "for example". Set it to a path
    /// that is real for your API, for example <c>country/3fa85f64-5717-4562-b3fc-2c963f66afa6</c>. Defaults to
    /// <c>order/{id} (with a concrete id) or /order?itemsPerPage=5</c>.
    /// </summary>
    public string PathExample { get; set; } = "order/{id} (with a concrete id) or /order?itemsPerPage=5";

    internal AspNetCoreApiExplorerOptions ToShapingOptions() => new()
    {
        Invocation = AspNetCoreInvocationMode.Pipeline,
        ConfigureRequest = ConfigureRequest,
        FailOnErrorStatus = FailOnErrorStatus,
        ArtifactDirectory = ArtifactDirectory,
        DescribeFailure = DescribeFailure,
    };
}
