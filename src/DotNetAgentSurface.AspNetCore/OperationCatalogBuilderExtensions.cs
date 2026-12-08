using System.Reflection;
using System.Runtime.CompilerServices;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: InternalsVisibleTo("DotNetAgentSurface.AspNetCore.Tests.Unit")]

namespace DotNetAgentSurface.AspNetCore;

/// <summary>Registers API Explorer endpoints as catalog operations.</summary>
public static class OperationCatalogBuilderExtensions
{
    /// <summary>
    /// Discovers MVC and Minimal API descriptions through ApiExplorer and registers invocations for their resolved route endpoints.
    /// Endpoints carrying authorization metadata are cataloged with their metadata so an authorization policy can
    /// evaluate them before invocation. Map all routes before calling this method, because it reads the current
    /// <paramref name="endpointDataSources"/> immediately. For DI registration, prefer
    /// <see cref="AgentSurfaceServiceCollectionExtensions.AddAgentSurfaceFromApiExplorer(IServiceCollection, Action{OperationCatalogBuilder}?)"/>,
    /// which defers construction until the catalog is resolved.
    /// </summary>
    public static OperationCatalogBuilder AddFromApiExplorer(
        this OperationCatalogBuilder builder,
        IApiDescriptionGroupCollectionProvider apiExplorer,
        IEnumerable<EndpointDataSource> endpointDataSources,
        IServiceProvider applicationServices)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(apiExplorer);
        ArgumentNullException.ThrowIfNull(endpointDataSources);
        ArgumentNullException.ThrowIfNull(applicationServices);

        return builder.AddFromApiExplorerCore(apiExplorer, endpointDataSources, applicationServices, null, null);
    }

    /// <summary>
    /// Discovers the API Explorer descriptions of a configured, unstarted <paramref name="app"/> and registers one operation
    /// per description. Call it after the application's pipeline and routes are configured (for example after
    /// <c>MapControllers</c>). With <see cref="AspNetCoreInvocationMode.Pipeline"/> requests run through the application's
    /// full middleware pipeline, which is built once on first invocation; the host is never started.
    /// </summary>
    /// <param name="builder">The catalog builder.</param>
    /// <param name="app">The application; it must implement <see cref="IApplicationBuilder"/>, as <c>WebApplication</c> does.</param>
    /// <param name="configure">Optional options callback.</param>
    public static OperationCatalogBuilder AddFromApiExplorer(
        this OperationCatalogBuilder builder,
        IHost app,
        Action<AspNetCoreApiExplorerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(app);

        var options = new AspNetCoreApiExplorerOptions();
        configure?.Invoke(options);
        return builder.AddFromApiExplorer(app, options);
    }

    internal static OperationCatalogBuilder AddFromApiExplorer(this OperationCatalogBuilder builder, IHost app, AspNetCoreApiExplorerOptions options)
    {
        if (app is not IApplicationBuilder application)
        {
            throw new ArgumentException($"The host must implement {nameof(IApplicationBuilder)} (for example a WebApplication).", nameof(app));
        }

        var services = app.Services;
        var dataSources = app is IEndpointRouteBuilder routes
            ? routes.DataSources
            : services.GetServices<EndpointDataSource>();
        var pipeline = new Lazy<RequestDelegate>(() => AspNetCorePipeline.Build(application), LazyThreadSafetyMode.ExecutionAndPublication);
        return builder.AddFromApiExplorerCore(
            services.GetRequiredService<IApiDescriptionGroupCollectionProvider>(),
            dataSources,
            services,
            options,
            pipeline);
    }

    private static OperationCatalogBuilder AddFromApiExplorerCore(
        this OperationCatalogBuilder builder,
        IApiDescriptionGroupCollectionProvider apiExplorer,
        IEnumerable<EndpointDataSource> endpointDataSources,
        IServiceProvider applicationServices,
        AspNetCoreApiExplorerOptions? options,
        Lazy<RequestDelegate>? pipeline)
    {
        var settings = options ?? new AspNetCoreApiExplorerOptions();
        var usePipeline = settings.Invocation == AspNetCoreInvocationMode.Pipeline;
        if (usePipeline && pipeline is null)
        {
            throw new InvalidOperationException("Pipeline invocation requires the application; use the IHost overload.");
        }

        var endpoints = endpointDataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>().ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discoveredEndpoints = new HashSet<RouteEndpoint>();

        foreach (var description in apiExplorer.ApiDescriptionGroups.Items.SelectMany(static group => group.Items)
                     .OrderBy(static description => description.HttpMethod, StringComparer.Ordinal)
                     .ThenBy(static description => description.RelativePath, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(description.HttpMethod) || string.IsNullOrWhiteSpace(description.RelativePath))
            {
                continue;
            }

            var endpoint = FindEndpoint(description, endpoints);
            if (endpoint is null && !usePipeline)
            {
                continue;
            }

            if (endpoint is not null)
            {
                discoveredEndpoints.Add(endpoint);
            }

            var name = CreateUniqueName(description.HttpMethod, description.RelativePath, names);
            var metadata = description.ActionDescriptor.EndpointMetadata.Concat(endpoint?.Metadata ?? []).ToArray();
            ApiEndpointTarget target = usePipeline
                ? new PipelineEndpointTarget(pipeline!, applicationServices, settings)
                : new DirectEndpointTarget(endpoint!, applicationServices, settings);
            var invocation = new ApiEndpointInvocation(target, description.HttpMethod, description.RelativePath, $"{description.HttpMethod} /{description.RelativePath}");
            var handler = ResolveHandlerMethod(description.ActionDescriptor, endpoint);
            builder.Add(name,
                invocation.CreateDelegate(description.ParameterDescriptions),
                registration =>
                {
                    registration.DocumentationMethod = handler;
                    registration.FallbackDescription = $"Invokes ASP.NET Core {description.HttpMethod} /{description.RelativePath}.";
                    registration.Category = "aspnetcore";
                    registration.PolicyMetadata.AddRange(metadata);
                    if (settings.UseEndpointAuthorizationPolicy)
                    {
                        registration.InvocationPolicies.Add(new AspNetCoreEndpointAuthorizationPolicy(applicationServices));
                    }
                });
        }

        // Minimal API descriptions are populated when the host starts. The in-process CLI deliberately
        // avoids starting Kestrel, so register simple endpoint fallbacks that API Explorer has not yet exposed.
        // Only register parameterless endpoints; parameterized routes require API Explorer descriptions.
        foreach (var endpoint in endpoints.Where(endpoint => !discoveredEndpoints.Contains(endpoint) && !endpoint.RoutePattern.Parameters.Any()))
        {
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            if (methods is null)
            {
                continue;
            }

            foreach (var httpMethod in methods.Where(static method => !string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)))
            {
                var path = endpoint.RoutePattern.RawText?.Trim('/');
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                ApiEndpointTarget target = usePipeline
                    ? new PipelineEndpointTarget(pipeline!, applicationServices, settings)
                    : new DirectEndpointTarget(endpoint, applicationServices, settings);
                var invocation = new ApiEndpointInvocation(target, httpMethod, path, endpoint.DisplayName ?? path);
                var handler = ResolveHandlerMethod(endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor>(), endpoint);
                builder.Add(CreateUniqueName(httpMethod, path, names),
                    invocation.CreateDelegate([]), registration =>
                    {
                        registration.DocumentationMethod = handler;
                        registration.FallbackDescription = $"Invokes ASP.NET Core {httpMethod} /{path}.";
                        registration.Category = "aspnetcore";
                        registration.PolicyMetadata.AddRange(endpoint.Metadata);
                        if (settings.UseEndpointAuthorizationPolicy)
                        {
                            registration.InvocationPolicies.Add(new AspNetCoreEndpointAuthorizationPolicy(applicationServices));
                        }
                    });
            }
        }

        return builder;
    }

    private static MethodInfo? ResolveHandlerMethod(Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor? action, RouteEndpoint? endpoint)
        => (action as Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor)?.MethodInfo ?? endpoint?.Metadata.GetMetadata<MethodInfo>();

    private static RouteEndpoint? FindEndpoint(ApiDescription description, IEnumerable<RouteEndpoint> endpoints)
    {
        var path = NormalizePath(description.RelativePath!);
        return endpoints.FirstOrDefault(endpoint =>
            string.Equals(NormalizePath(endpoint.RoutePattern.RawText), path, StringComparison.OrdinalIgnoreCase) &&
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(description.HttpMethod!, StringComparer.OrdinalIgnoreCase) == true);
    }

    private static string CreateUniqueName(string method, string path, ISet<string> names)
    {
        var stem = $"aspnet_{method}_{path}";
        var name = new string(stem.Select(static character => char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_').ToArray()).Trim('_');
        if (names.Add(name)) return name;
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{name}_{suffix}";
            if (names.Add(candidate)) return candidate;
        }
    }

    private static string NormalizePath(string? path) => "/" + (path ?? string.Empty).Trim('/');
}

/// <summary>Response returned by an in-process anonymous endpoint invocation.</summary>
public sealed record AspNetCoreEndpointResponse(int StatusCode, string? ContentType, string Body);

