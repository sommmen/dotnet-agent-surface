using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http;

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
}
