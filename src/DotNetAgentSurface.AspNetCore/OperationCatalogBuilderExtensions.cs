using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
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

    internal static OperationCatalogBuilder AddFromApiExplorer(
        this OperationCatalogBuilder builder,
        IApiDescriptionGroupCollectionProvider apiExplorer,
        IEnumerable<EndpointDataSource> endpointDataSources,
        IServiceProvider applicationServices,
        AspNetCoreApiExplorerOptions? options)
        => builder.AddFromApiExplorerCore(apiExplorer, endpointDataSources, applicationServices, options, null);

    private static OperationCatalogBuilder AddFromApiExplorerCore(
        this OperationCatalogBuilder builder,
        IApiDescriptionGroupCollectionProvider apiExplorer,
        IEnumerable<EndpointDataSource> endpointDataSources,
        IServiceProvider applicationServices,
        AspNetCoreApiExplorerOptions? options,
        Lazy<RequestDelegate>? pipeline)
    {
        var shaped = options is not null;
        var settings = options ?? new AspNetCoreApiExplorerOptions { FailOnErrorStatus = false };
        var usePipeline = settings.Invocation == AspNetCoreInvocationMode.Pipeline;
        if (usePipeline && pipeline is null)
        {
            throw new InvalidOperationException("Pipeline invocation requires the application; use the IHost overload.");
        }

        var endpoints = endpointDataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>().ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discoveredEndpoints = new HashSet<RouteEndpoint>();
        var registrations = new List<(ApiDescription Description, RouteEndpoint? Endpoint, IReadOnlyList<object> Metadata)>();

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

            registrations.Add((description, endpoint, description.ActionDescriptor.EndpointMetadata.Concat(endpoint?.Metadata ?? []).ToArray()));
        }

        // Minimal API descriptions are populated when the host starts. The in-process CLI deliberately
        // avoids starting Kestrel, so register simple endpoint fallbacks that API Explorer has not yet exposed.
        // Only register parameterless endpoints; parameterized routes require API Explorer descriptions.
        foreach (var endpoint in endpoints.Where(endpoint => !discoveredEndpoints.Contains(endpoint) && !endpoint.RoutePattern.Parameters.Any()))
        {
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            var path = endpoint.RoutePattern.RawText?.Trim('/');
            if (methods is null || string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            foreach (var httpMethod in methods.Where(static method => !string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)))
            {
                var action = endpoint.Metadata.GetMetadata<ActionDescriptor>() ?? new ActionDescriptor { DisplayName = endpoint.DisplayName };
                if (action.EndpointMetadata is null || action.EndpointMetadata.Count == 0)
                {
                    action.EndpointMetadata = endpoint.Metadata.ToList();
                }

                var description = new ApiDescription { HttpMethod = httpMethod, RelativePath = path, ActionDescriptor = action };
                registrations.Add((description, endpoint, endpoint.Metadata.ToArray()));
            }
        }

        var categoryNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (description, endpoint, metadata) in registrations)
        {
            if (AgentSurfaceIgnore.IsIgnored(metadata))
            {
                continue;
            }

            if (settings.Include?.Invoke(description) == false)
            {
                continue;
            }

            var category = settings.Category?.Invoke(description) ?? "aspnetcore";
            if (!categoryNames.TryGetValue(category, out var namesInCategory))
            {
                namesInCategory = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                categoryNames[category] = namesInCategory;
            }

            ApiEndpointTarget target = usePipeline
                ? new PipelineEndpointTarget(pipeline!, applicationServices, settings)
                : new DirectEndpointTarget(endpoint!, applicationServices, settings);
            var invocation = new ApiEndpointInvocation(target, description.HttpMethod!, description.RelativePath!, $"{description.HttpMethod} /{description.RelativePath}", shaped ? settings : null);
            Delegate implementation;
            try
            {
                implementation = invocation.CreateDelegate(description.ParameterDescriptions, typed: shaped);
            }
            catch (InvalidOperationException exception)
            {
                settings.OnSkipped?.Invoke(description, exception.Message);
                continue;
            }

            var name = settings.Name is { } nameFactory
                ? MakeUnique(nameFactory(description), "-", namesInCategory)
                : MakeUnique(CreateDefaultName(description.HttpMethod!, description.RelativePath!), "_", names);
            var handler = ResolveHandlerMethod(description.ActionDescriptor, endpoint);
            var safety = shaped ? (settings.SafetyLevel ?? DefaultSafetyLevel)(description) : AgentSafetyLevel.Safe;
            builder.Add(name,
                implementation,
                registration =>
                {
                    registration.DocumentationMethod = handler;
                    registration.FallbackDescription = $"Invokes ASP.NET Core {description.HttpMethod} /{description.RelativePath}.";
                    registration.Category = category;
                    foreach (var (parameterName, schemaType) in invocation.SchemaTypes)
                    {
                        registration.ParameterSchemaTypes[parameterName] = schemaType;
                    }

                    registration.PolicyMetadata.AddRange(metadata);
                    if (settings.UseEndpointAuthorizationPolicy)
                    {
                        registration.InvocationPolicies.Add(new AspNetCoreEndpointAuthorizationPolicy(applicationServices));
                    }

                    if (shaped)
                    {
                        ApplyVerbSemantics(registration, description.HttpMethod!, safety);
                    }
                });
        }

        return builder;
    }

    /// <summary>The default for <see cref="AspNetCoreApiExplorerOptions.SafetyLevel"/>.</summary>
    internal static AgentSafetyLevel DefaultSafetyLevel(ApiDescription description) => DefaultSafetyLevel(description.HttpMethod);

    internal static AgentSafetyLevel DefaultSafetyLevel(string? httpMethod) => httpMethod?.ToUpperInvariant() switch
    {
        "GET" or "HEAD" => AgentSafetyLevel.Safe,
        "DELETE" => AgentSafetyLevel.Dangerous,
        _ => AgentSafetyLevel.Confirm,
    };

    internal static void ApplyVerbSemantics(OperationRegistrationOptions registration, string httpMethod, AgentSafetyLevel safety)
    {
        var method = httpMethod.ToUpperInvariant();
        registration.SafetyLevel = safety;
        registration.ReadOnly = method is "GET" or "HEAD";
        registration.Destructive = method == "DELETE";
        registration.Idempotent = method is "GET" or "HEAD" or "PUT" or "DELETE";
        if (safety != AgentSafetyLevel.Safe)
        {
            registration.InvocationPolicies.Add(new DangerousOperationConfirmationPolicy());
        }
    }

    private static MethodInfo? ResolveHandlerMethod(ActionDescriptor? action, RouteEndpoint? endpoint)
        => (action as Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor)?.MethodInfo ?? endpoint?.Metadata.GetMetadata<MethodInfo>();

    private static RouteEndpoint? FindEndpoint(ApiDescription description, IEnumerable<RouteEndpoint> endpoints)
    {
        var path = NormalizePath(description.RelativePath!);
        return endpoints.FirstOrDefault(endpoint =>
            string.Equals(NormalizePath(endpoint.RoutePattern.RawText), path, StringComparison.OrdinalIgnoreCase) &&
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(description.HttpMethod!, StringComparer.OrdinalIgnoreCase) == true);
    }

    private static string CreateDefaultName(string method, string path)
    {
        var stem = $"aspnet_{method}_{path}";
        return new string(stem.Select(static character => char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_').ToArray()).Trim('_');
    }

    private static string MakeUnique(string name, string separator, ISet<string> names)
    {
        if (names.Add(name)) return name;
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{name}{separator}{suffix}";
            if (names.Add(candidate)) return candidate;
        }
    }

    private static string NormalizePath(string? path) => "/" + (path ?? string.Empty).Trim('/');
}

/// <summary>Response returned by an in-process endpoint invocation.</summary>
/// <param name="StatusCode">The HTTP status code.</param>
/// <param name="ContentType">The response content type, when set.</param>
/// <param name="Body">The response body as text; empty when the body is binary and was written to <see cref="BodyFile"/>.</param>
public sealed record AspNetCoreEndpointResponse(int StatusCode, string? ContentType, [property: JsonIgnore] string Body)
{
    /// <summary>
    /// Gets the parsed body when the response is JSON and the operation was registered with
    /// <see cref="AspNetCoreApiExplorerOptions"/>; otherwise <see langword="null"/>.
    /// </summary>
    [JsonIgnore]
    public JsonElement? Json { get; init; }

    /// <summary>
    /// Gets every response header, with case-insensitive names. Multiple values of one header are joined with <c>, </c>.
    /// It is serialized only when <see cref="IncludeHeaders"/> is set, which the CLI does for <c>--headers</c>.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets whether the serialized result includes <see cref="Headers"/>.</summary>
    [JsonIgnore]
    public bool IncludeHeaders { get; init; }

    /// <summary>
    /// Gets the full path of the file the body was written to when it is not text or JSON, or <see langword="null"/>
    /// when the body is text and available as <see cref="Body"/>.
    /// </summary>
    [JsonPropertyOrder(2)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BodyFile { get; init; }

    /// <summary>Gets the size in bytes of the file at <see cref="BodyFile"/>; zero when the body is text.</summary>
    [JsonIgnore]
    public long ContentLength { get; init; }

    /// <summary>Gets whether <see cref="StatusCode"/> is a 2xx status.</summary>
    [JsonIgnore]
    public bool IsSuccessStatusCode => StatusCode is >= 200 and <= 299;

    // Serialized as "Headers" only on request, sorted so output is stable.
    [JsonInclude]
    [JsonPropertyName(nameof(Headers))]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private SortedDictionary<string, string>? SerializedHeaders => IncludeHeaders
        ? new SortedDictionary<string, string>(Headers.ToDictionary(static pair => pair.Key, static pair => pair.Value), StringComparer.OrdinalIgnoreCase)
        : null;

    // Serialized as "Body" so renderers show JSON bodies as structure instead of an escaped string.
    [JsonInclude]
    [JsonPropertyName(nameof(Body))]
    [JsonPropertyOrder(2)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private object? SerializedBody => BodyFile is not null ? null : Json is { } json ? json : Body;

    [JsonInclude]
    [JsonPropertyName(nameof(ContentLength))]
    [JsonPropertyOrder(3)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private long? SerializedContentLength => BodyFile is null ? null : ContentLength;
}
