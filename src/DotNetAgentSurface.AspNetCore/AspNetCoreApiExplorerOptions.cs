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
}
