using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>How a cataloged ASP.NET Core operation reaches its endpoint.</summary>
public enum AspNetCoreInvocationMode
{
    /// <summary>
    /// Calls the matched <see cref="Microsoft.AspNetCore.Routing.RouteEndpoint"/>'s request delegate directly. Middleware
    /// (authentication, localization, exception handling) does not run, and descriptions without a matching route
    /// endpoint are skipped.
    /// </summary>
    Direct,

    /// <summary>
    /// Sends each request through the application's full middleware pipeline, built once from the host on first use
    /// without starting the server. The request path is built from the API description, so constrained routes and
    /// legacy <c>UseMvc</c> routing work.
    /// </summary>
    Pipeline,
}

/// <summary>Configures how API Explorer descriptions become catalog operations.</summary>
public sealed class AspNetCoreApiExplorerOptions
{
    /// <summary>Gets or sets how operations invoke their endpoint. Defaults to <see cref="AspNetCoreInvocationMode.Direct"/>.</summary>
    public AspNetCoreInvocationMode Invocation { get; set; } = AspNetCoreInvocationMode.Direct;

    /// <summary>
    /// Gets or sets a callback that prepares every request before it is sent, for example to turn
    /// <see cref="OperationInvocationContext.Credential"/> into an <c>Authorization</c> header. It receives the trusted
    /// invocation context the host passed to the invoker, or <see langword="null"/> when none was supplied.
    /// </summary>
    public Func<HttpContext, OperationInvocationContext?, ValueTask>? ConfigureRequest { get; set; }

    /// <summary>
    /// Gets or sets whether endpoint <c>[Authorize]</c> metadata is evaluated against
    /// <see cref="OperationInvocationContext.Principal"/> before invocation. Defaults to <see langword="true"/>. Disable it
    /// in <see cref="AspNetCoreInvocationMode.Pipeline"/> mode when the application's own authentication middleware
    /// authenticates the request, for example from a header set by <see cref="ConfigureRequest"/>.
    /// </summary>
    public bool UseEndpointAuthorizationPolicy { get; set; } = true;

    /// <summary>Gets or sets a filter; descriptions for which it returns <see langword="false"/> are not cataloged.</summary>
    public Func<ApiDescription, bool>? Include { get; set; }

    /// <summary>
    /// Gets or sets the category of each operation, a whitespace-separated command path such as <c>api orders</c>.
    /// Defaults to <c>aspnetcore</c>.
    /// </summary>
    public Func<ApiDescription, string>? Category { get; set; }

    /// <summary>
    /// Gets or sets the operation name within its category, for example <c>get-by-id</c>. Collisions within a category get
    /// a numeric suffix (<c>get-2</c>). Defaults to <c>aspnet_&lt;method&gt;_&lt;path&gt;</c>.
    /// </summary>
    public Func<ApiDescription, string>? Name { get; set; }

    /// <summary>
    /// Gets or sets the safety level of each operation. Defaults to the HTTP verb: <c>GET</c>/<c>HEAD</c> are
    /// <see cref="AgentSafetyLevel.Safe"/>, <c>DELETE</c> is <see cref="AgentSafetyLevel.Dangerous"/> and every other verb
    /// is <see cref="AgentSafetyLevel.Confirm"/>. Gated operations carry a <see cref="DangerousOperationConfirmationPolicy"/>,
    /// and the read-only, destructive and idempotent hints follow the verb.
    /// </summary>
    public Func<ApiDescription, AgentSafetyLevel>? SafetyLevel { get; set; }

    /// <summary>
    /// Gets or sets whether a non-2xx response fails the invocation (CLI exit code 1) with <c>HTTP &lt;code&gt; &lt;reason&gt;</c>,
    /// the response body and the <see cref="DescribeFailure"/> hint. Defaults to <see langword="true"/>; when
    /// <see langword="false"/> the <see cref="AspNetCoreEndpointResponse"/> is returned whatever its status.
    /// </summary>
    public bool FailOnErrorStatus { get; set; } = true;

    /// <summary>
    /// Gets or sets the directory that receives response bodies that are not text or JSON (PDFs, images, archives, other
    /// binary content). Defaults to <c>dotnet-agent-surface/artifacts</c> under <see cref="Path.GetTempPath"/>; the directory is created
    /// when missing. The result then carries <see cref="AspNetCoreEndpointResponse.BodyFile"/> instead of a body.
    /// </summary>
    public string? ArtifactDirectory { get; set; }

    /// <summary>Gets or sets a callback that adds a caller-facing hint to a failed response, or returns <see langword="null"/> for none.</summary>
    public Func<AspNetCoreEndpointResponse, string?>? DescribeFailure { get; set; }

    /// <summary>
    /// Gets or sets a callback for a description that cannot become an operation, for example because it has more than
    /// one body. Inputs repeated under the same name are merged, not skipped. The description is skipped and the rest of the catalog is still built. The default
    /// skips silently.
    /// </summary>
    public Action<ApiDescription, string>? OnSkipped { get; set; }
}
