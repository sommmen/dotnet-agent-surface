using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>Registers generic HTTP commands that call any API route of an application in-process.</summary>
public static partial class ApiExplorerHttpCommandExtensions
{
    private const int MaxSuggestions = 5;

    /// <summary>
    /// Registers one command per HTTP verb (<c>get</c>, <c>post</c>, <c>put</c>, <c>patch</c>, <c>delete</c>) that sends a
    /// request to any route of the application through its full middleware pipeline, plus <c>routes</c> to find routes and
    /// <c>route</c> to describe one. The catalog stays small however many endpoints the application has, and the path
    /// the caller types is matched case-insensitively against the API Explorer routes before anything is sent.
    /// </summary>
    /// <remarks>
    /// Safety follows the verb: <c>get</c> is safe, <c>post</c>, <c>put</c> and <c>patch</c> need confirmation and
    /// <c>delete</c> is dangerous. A path that matches no route, or a verb the route does not accept, is a usage error
    /// (CLI exit code 2) and sends nothing; an HTTP error status from the endpoint fails the call (exit code 1). The
    /// pipeline is built once on first use and the host is never started. Map all routes before the first invocation.
    /// </remarks>
    /// <param name="builder">The catalog builder.</param>
    /// <param name="app">The application; it must implement <see cref="IApplicationBuilder"/>, as <c>WebApplication</c> does.</param>
    /// <param name="configure">Optional options callback.</param>
    public static OperationCatalogBuilder AddApiExplorerHttpCommands(
        this OperationCatalogBuilder builder,
        IHost app,
        Action<ApiExplorerHttpCommandOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(app);

        if (app is not IApplicationBuilder application)
        {
            throw new ArgumentException($"The host must implement {nameof(IApplicationBuilder)} (for example a WebApplication).", nameof(app));
        }

        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new PlatformNotSupportedException("The HTTP commands need dynamic code generation (System.Reflection.Emit), which this runtime does not support.");
        }

        var options = new ApiExplorerHttpCommandOptions();
        configure?.Invoke(options);
        var shortcuts = ValidateShortcuts(options.QueryShortcuts);

        var services = app.Services;
        var index = new Lazy<ApiRouteIndex>(() => ApiRouteIndex.Create(services, options.Include, options.SafetyLevel), LazyThreadSafetyMode.ExecutionAndPublication);
        var pipeline = new Lazy<RequestDelegate>(() => AspNetCorePipeline.Build(application), LazyThreadSafetyMode.ExecutionAndPublication);
        var shaping = options.ToShapingOptions();
        var target = new PipelineEndpointTarget(pipeline, services, shaping);
        var commands = new CommandNames(options);

        foreach (var verb in options.Verbs.Select(static verb => verb.Trim().ToUpperInvariant()).Where(static verb => verb.Length > 0).Distinct())
        {
            AddVerb(builder, verb, options, shortcuts, index, target, shaping, commands);
        }

        if (options.IncludeRouteCommands)
        {
            AddRouteCommands(builder, options, index, commands);
        }

        return builder;
    }

    private static void AddVerb(
        OperationCatalogBuilder builder,
        string verb,
        ApiExplorerHttpCommandOptions options,
        IReadOnlyList<(string Key, string Parameter)> shortcuts,
        Lazy<ApiRouteIndex> index,
        PipelineEndpointTarget target,
        AspNetCoreApiExplorerOptions shaping,
        CommandNames commands)
    {
        var hasBody = verb is "POST" or "PUT" or "PATCH";
        var inputs = new List<EmittedInput>
        {
            new("path", typeof(string), false, null, $"Request path, for example {options.PathExample}; matched case-insensitively against the API routes."),
            new("query", typeof(string[]), true, null, "Query string entry as key=value; repeat the flag for more. Values are URL-encoded for you."),
        };
        if (hasBody)
        {
            inputs.Add(new EmittedInput("body", typeof(JsonElement?), true, null, $"JSON request body (inline, @file or - for stdin); required when the matched route takes a body; see `{commands.Path("route")} <method> <path>`."));
        }

        inputs.AddRange(shortcuts.Select(static shortcut => new EmittedInput(shortcut.Parameter, typeof(string), true, null, $"Query string value sent as '{shortcut.Key}'.")));

        var bodyIndex = hasBody ? 2 : -1;
        var firstShortcut = hasBody ? 3 : 2;
        var implementation = EmittedEndpointDelegate.Create(inputs, (arguments, context, cancellationToken) =>
        {
            var query = new List<KeyValuePair<string, string>>();
            foreach (var entry in arguments[1] as string[] ?? [])
            {
                var separator = entry.IndexOf('=', StringComparison.Ordinal);
                query.Add(separator < 0 ? new(entry, string.Empty) : new(entry[..separator], entry[(separator + 1)..]));
            }

            for (var position = 0; position < shortcuts.Count; position++)
            {
                if (arguments[firstShortcut + position] is string value)
                {
                    query.Add(new(shortcuts[position].Key, value));
                }
            }

            byte[]? body = null;
            if (bodyIndex >= 0 && arguments[bodyIndex] is JsonElement { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } json)
            {
                body = Encoding.UTF8.GetBytes(json.GetRawText());
            }

            return SendAsync(verb, arguments[0] as string, query, body, context, index.Value, target, shaping, commands, cancellationToken);
        });

        var name = commands.Name(verb.ToLowerInvariant());
        builder.Add(
            name,
            $"Sends an HTTP {verb} to any API route in-process through the application pipeline. Discover routes with `{commands.Name("routes")}`, inspect one with `{commands.Name("route")}`.",
            implementation,
            registration =>
            {
                registration.Category = options.Category;
                registration.PositionalParameters.Add("path");
                OperationCatalogBuilderExtensions.ApplyVerbSemantics(registration, verb, OperationCatalogBuilderExtensions.DefaultSafetyLevel(verb));
            });
    }

    private static async Task<AspNetCoreEndpointResponse> SendAsync(
        string verb,
        string? rawPath,
        List<KeyValuePair<string, string>> extraQuery,
        byte[]? body,
        OperationInvocationContext? context,
        ApiRouteIndex index,
        PipelineEndpointTarget target,
        AspNetCoreApiExplorerOptions shaping,
        CommandNames commands,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new OperationUsageException("A request path is required, for example `order/123`.");
        }

        var (path, rawQuery) = ApiRoutePath.Split(rawPath.Trim());
        var match = index.Match(verb, path) ?? throw NoRoute(index, verb, path);
        EnforceBody(match.Route, body is not null, commands);

        var query = new QueryBuilder();
        foreach (var (key, values) in QueryHelpers.ParseQuery(rawQuery))
        {
            foreach (var value in values)
            {
                query.Add(key, value ?? string.Empty);
            }
        }

        foreach (var (key, value) in extraQuery)
        {
            query.Add(key, value);
        }

        var description = match.Route.Description;
        var request = new ApiEndpointRequest(verb, path, query.ToQueryString(), match.RouteValues, body, context)
        {
            EndpointGuard = endpoint => ExposedEndpoint.Matches(endpoint, description),
        };
        var response = await target.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return ApiEndpointInvocation.Shape(response, context, shaping);
    }

    private static void EnforceBody(ApiRouteInfo route, bool bodySupplied, CommandNames commands)
    {
        var parameter = ApiRouteIndex.FindBody(route.Description);
        var hint = $"See `{commands.Path("route")} {route.Method.ToLowerInvariant()} {route.Template}`.";
        if (parameter is null)
        {
            if (bodySupplied)
            {
                throw new OperationUsageException($"{route.Method} {route.Template} does not take a request body; drop --body. {hint}");
            }

            return;
        }

        if (!bodySupplied && ApiRouteIndex.IsBodyRequired(parameter))
        {
            throw new OperationUsageException($"{route.Method} {route.Template} requires a request body ({OperationTypeNames.Format(parameter.Type ?? typeof(JsonElement))}); pass --body @file.json. {hint}");
        }
    }

    private static void AddRouteCommands(OperationCatalogBuilder builder, ApiExplorerHttpCommandOptions options, Lazy<ApiRouteIndex> index, CommandNames commands)
    {
        builder.Add(
            commands.Name("routes"),
            "Lists the API routes (method, template, summary, safety), optionally filtered. Inspect one with `" + commands.Name("route") + "`.",
            ([Description("Text the route template or summary contains, case-insensitive.")] string? text = null,
             [Description("Only routes with this HTTP method.")] string? method = null,
             [Description("Only routes whose template starts with this prefix.")] string? prefix = null) => index.Value.Search(text, method, prefix).Select(static route => new RouteRow(route.Method, route.Template, route.Summary, route.SafetyLevel.ToString())).ToArray(),
            registration =>
            {
                registration.Category = options.Category;
                registration.PositionalParameters.Add("text");
                registration.ReadOnly = true;
                registration.Idempotent = true;
            });

        builder.Add(
            commands.Name("route"),
            "Describes the API routes a path matches (`route <path>`) or one route (`route <method> <path>`): template, parameters, request body type and JSON schema, safety and an example command. Add --full to see every field of a list.",
            ([Description("The request path, or the HTTP method when a path follows.")] string target,
             [Description("The request path when the first argument is the HTTP method.")] string? path = null) => Describe(index.Value, commands, target, path),
            registration =>
            {
                registration.Category = options.Category;
                registration.PositionalParameters.Add("target");
                registration.PositionalParameters.Add("path");
                registration.ReadOnly = true;
                registration.Idempotent = true;
            });
    }

    private static object Describe(ApiRouteIndex index, CommandNames commands, string target, string? path)
    {
        IReadOnlyList<ApiRouteInfo> routes;
        if (string.IsNullOrWhiteSpace(path))
        {
            var requestPath = ApiRoutePath.Split(target).Path;
            routes = index.MatchAnyMethod(requestPath);
            if (routes.Count == 0)
            {
                throw NoRoute(index, "GET", requestPath);
            }
        }
        else
        {
            var requestPath = ApiRoutePath.Split(path).Path;
            var method = target.Trim().ToUpperInvariant();
            routes = index.Match(method, requestPath) is { } match ? [match.Route] : throw NoRoute(index, method, requestPath);
        }

        var views = routes.Select(route => RouteView.Create(index.Describe(route), commands)).ToArray();
        return views.Length == 1 ? views[0] : views;
    }

    private static OperationUsageException NoRoute(ApiRouteIndex index, string method, PathString path)
    {
        var shown = path.Value;
        var otherMethods = index.MatchAnyMethod(path);
        if (otherMethods.Count > 0)
        {
            var template = otherMethods[0].ConstrainedTemplate;
            var methods = otherMethods.Where(route => route.ConstrainedTemplate == template).Select(static route => route.Method).Distinct().Order(StringComparer.Ordinal);
            return new OperationUsageException($"`{template}` exists for {string.Join(", ", methods)}; not {method}.");
        }

        var suggestions = index.Suggest(method, path, MaxSuggestions);
        return new OperationUsageException(suggestions.Count == 0
            ? $"No route matches {method} {shown}. List the routes with `routes`."
            : $"No route matches {method} {shown}. Did you mean: {string.Join(", ", suggestions.Select(static route => $"{route.Method} {route.ConstrainedTemplate}"))}");
    }

    private static IReadOnlyList<(string Key, string Parameter)> ValidateShortcuts(IEnumerable<string> shortcuts)
    {
        var reserved = new HashSet<string>(["path", "query", "body"], StringComparer.OrdinalIgnoreCase);
        var result = new List<(string, string)>();
        foreach (var key in shortcuts.Where(static key => !string.IsNullOrWhiteSpace(key)).Select(static key => key.Trim()))
        {
            var parameter = new string(key.Select(static character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
            parameter = char.ToLowerInvariant(parameter[0]) + parameter[1..];
            if (char.IsDigit(parameter[0]) || reserved.Contains(parameter) || result.Any(existing => string.Equals(existing.Item2, parameter, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"The query shortcut '{key}' is reserved, starts with a digit or duplicates another shortcut.", nameof(shortcuts));
            }

            result.Add((key, parameter));
        }

        return result;
    }

    [GeneratedRegex(@"\{\*{0,2}(?<name>[^{}:=?*]+)[^{}]*\}")]
    private static partial Regex TemplateParameter();

    private sealed class CommandNames(ApiExplorerHttpCommandOptions options)
    {
        public string Name(string name) => options.CommandName?.Invoke(name) is { Length: > 0 } renamed ? renamed : name;

        public string Path(string name) => string.Join(' ', new[] { options.Category, Name(name) }.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }

    private sealed record RouteRow(string Method, string Template, string? Summary, string Safety);

    private sealed record RouteView(
        string Method,
        string Template,
        string ConstrainedTemplate,
        string Safety,
        string? Summary,
        IReadOnlyList<ApiRouteParameter> Parameters,
        string? BodyType,
        bool BodyRequired,
        JsonElement? BodySchema,
        string Example)
    {
        public static RouteView Create(ApiRouteDetails details, CommandNames commands)
        {
            var route = details.Route;
            var command = commands.Path(route.Method.ToLowerInvariant());
            var path = TemplateParameter().Replace(route.Template, static match => $"<{match.Groups["name"].Value}>");
            var example = new StringBuilder(command).Append(' ').Append(path);
            if (details.BodyType is not null)
            {
                example.Append(" --body @body.json");
            }

            if (route.Method != "GET" && route.Method != "HEAD")
            {
                example.Append(" --confirm");
            }

            if (route.Method == "DELETE")
            {
                example.Append(" --yes");
            }

            return new RouteView(route.Method, route.Template, route.ConstrainedTemplate, route.SafetyLevel.ToString(), route.Summary, details.Parameters, details.BodyType, details.BodyRequired, details.BodySchema, example.ToString());
        }
    }
}
