using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>Builds an application's request pipeline the way the host would when it starts, without starting it.</summary>
internal static class AspNetCorePipeline
{
    // Property keys ASP.NET Core uses to record which middleware the application already registered.
    private const string EndpointRouteBuilderKey = "__EndpointRouteBuilder";
    private const string GlobalEndpointRouteBuilderKey = "__GlobalEndpointRouteBuilder";
    private const string AuthenticationMiddlewareSetKey = "__AuthenticationMiddlewareSet";
    private const string AuthorizationMiddlewareSetKey = "__AuthorizationMiddlewareSet";

    /// <summary>
    /// Mirrors <c>WebApplicationBuilder</c>'s start-up composition: implicit routing and auth middleware when the
    /// application did not add them, the application's own pipeline, then the endpoint middleware for mapped routes.
    /// </summary>
    public static RequestDelegate Build(IApplicationBuilder application)
    {
        var root = application.New();
        var routes = application as IEndpointRouteBuilder;
        var hasEndpoints = routes is not null && routes.DataSources.Count > 0;

        if (hasEndpoints && !application.Properties.ContainsKey(EndpointRouteBuilderKey))
        {
            root.Properties.TryAdd(GlobalEndpointRouteBuilderKey, routes);
            root.UseRouting();
        }

        var services = application.ApplicationServices;
        if (services.GetService<IAuthenticationSchemeProvider>() is not null && !application.Properties.ContainsKey(AuthenticationMiddlewareSetKey))
        {
            root.UseAuthentication();
        }

        if (services.GetService<IAuthorizationHandlerProvider>() is not null && !application.Properties.ContainsKey(AuthorizationMiddlewareSetKey))
        {
            root.UseAuthorization();
        }

        root.Use(next =>
        {
            application.Run(next);
            return application.Build();
        });

        if (hasEndpoints)
        {
            root.UseEndpoints(static _ => { });
        }

        return root.Build();
    }
}
