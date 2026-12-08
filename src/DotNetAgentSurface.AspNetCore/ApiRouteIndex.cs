using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>One HTTP route of the application as reported by API Explorer.</summary>
/// <param name="Method">The upper-case HTTP method.</param>
/// <param name="Template">The route template without constraints, for example <c>orders/{id}</c>.</param>
/// <param name="ConstrainedTemplate">The route template with inline constraints, for example <c>orders/{id:guid}</c>; equal to <paramref name="Template"/> when the route has no attribute template.</param>
/// <param name="Summary">The handler's endpoint summary or XML documentation summary, or <see langword="null"/>.</param>
/// <param name="SafetyLevel">The safety level the HTTP method implies, or the level a custom resolver chose.</param>
public sealed record ApiRouteInfo(
    string Method,
    string Template,
    string ConstrainedTemplate,
    string? Summary,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentSafetyLevel>))] AgentSafetyLevel SafetyLevel)
{
    /// <summary>Gets the API Explorer description this route was built from. It is not serialized.</summary>
    [JsonIgnore]
    public ApiDescription Description { get; init; } = null!;
}

/// <summary>A route that matched a request path, with the values its parameters captured.</summary>
/// <param name="Route">The matched route.</param>
/// <param name="RouteValues">The route parameter values, keyed case-insensitively.</param>
public sealed record ApiRouteMatch(ApiRouteInfo Route, IReadOnlyDictionary<string, string> RouteValues);

/// <summary>One input of a route.</summary>
/// <param name="Name">The parameter name.</param>
/// <param name="Source">Where it is sent: <c>path</c>, <c>query</c>, <c>header</c> or <c>body</c>.</param>
/// <param name="Type">The friendly type name, as <see cref="OperationTypeNames.Format(Type)"/> writes it.</param>
/// <param name="Required">Whether the input must be supplied.</param>
public sealed record ApiRouteParameter(string Name, string Source, string Type, bool Required);

/// <summary>The inputs of a route.</summary>
/// <param name="Route">The described route.</param>
/// <param name="Parameters">Path, query and header parameters, then the body.</param>
/// <param name="BodyType">The friendly type name of the request body, or <see langword="null"/> when there is none.</param>
/// <param name="BodySchema">The JSON schema of the request body type, or <see langword="null"/> when there is no body.</param>
public sealed record ApiRouteDetails(ApiRouteInfo Route, IReadOnlyList<ApiRouteParameter> Parameters, string? BodyType, JsonElement? BodySchema)
{
    /// <summary>
    /// Gets whether a request must carry a body: the route has a body parameter that is required (a non-nullable
    /// <c>[FromBody]</c> model or <c>[Required]</c>) and does not allow an empty body
    /// (<c>[FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]</c>). <see langword="false"/> when the body is optional or there is none.
    /// </summary>
    public bool BodyRequired { get; init; }
}

/// <summary>
/// Indexes the routes API Explorer reports so a request path can be matched, near misses suggested and a route described,
/// without sending a request. Matching mirrors ASP.NET Core routing: literal segments compare case-insensitively, inline
/// constraints apply, and literal routes win over parameterized ones.
/// </summary>
public sealed class ApiRouteIndex
{
    private readonly IReadOnlyList<Entry> _entries;
    private OperationSchemaGenerator? _schemas;

    private ApiRouteIndex(IReadOnlyList<Entry> entries)
    {
        _entries = entries;
        Routes = [.. entries.Select(static entry => entry.Info).OrderBy(static route => route.Template, StringComparer.OrdinalIgnoreCase).ThenBy(static route => route.Method, StringComparer.Ordinal)];
    }

    /// <summary>Gets every indexed route, ordered by template then method.</summary>
    public IReadOnlyList<ApiRouteInfo> Routes { get; }

    /// <summary>Builds the index from the application's API Explorer descriptions.</summary>
    /// <param name="services">The application services; it must provide <see cref="IApiDescriptionGroupCollectionProvider"/>.</param>
    /// <param name="include">Optional filter; descriptions for which it returns <see langword="false"/> are not indexed.</param>
    /// <param name="safetyLevel">Optional safety level per description. Defaults to the HTTP method: GET and HEAD are safe, DELETE is dangerous, the rest need confirmation.</param>
    /// <param name="documentation">Optional documentation source for route summaries. Defaults to the XML files next to the application.</param>
    public static ApiRouteIndex Create(
        IServiceProvider services,
        Func<ApiDescription, bool>? include = null,
        Func<ApiDescription, AgentSafetyLevel>? safetyLevel = null,
        IOperationDocumentationSource? documentation = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var resolver = services.GetService<IInlineConstraintResolver>();
        var source = documentation ?? XmlOperationDocumentationSource.ProbeAppBaseDirectory();
        var safety = safetyLevel ?? OperationCatalogBuilderExtensions.DefaultSafetyLevel;
        var entries = new List<Entry>();
        var seen = new HashSet<(string, string)>();
        foreach (var description in services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(static group => group.Items))
        {
            if (string.IsNullOrWhiteSpace(description.HttpMethod) || string.IsNullOrWhiteSpace(description.RelativePath))
            {
                continue;
            }

            if (AgentSurfaceIgnore.IsIgnored(description.ActionDescriptor.EndpointMetadata ?? []) || include?.Invoke(description) == false)
            {
                continue;
            }

            var method = description.HttpMethod.ToUpperInvariant();
            var template = description.RelativePath.Trim('/');
            var constrained = description.ActionDescriptor.AttributeRouteInfo?.Template is { Length: > 0 } attribute ? attribute.Trim('/') : template;
            if (!seen.Add((method, constrained)))
            {
                continue;
            }

            var info = new ApiRouteInfo(method, template, constrained, ResolveSummary(description, source), safety(description)) { Description = description };
            entries.Add(Entry.Create(info, resolver));
        }

        return new ApiRouteIndex(entries);
    }

    /// <summary>Finds routes by free text, HTTP method and template prefix; every argument that is set must match.</summary>
    /// <param name="text">Case-insensitive text that the template or summary contains.</param>
    /// <param name="method">An HTTP method, compared case-insensitively.</param>
    /// <param name="prefix">A template prefix, compared case-insensitively; a leading <c>/</c> is ignored.</param>
    public IReadOnlyList<ApiRouteInfo> Search(string? text = null, string? method = null, string? prefix = null)
    {
        var trimmedPrefix = prefix?.Trim().TrimStart('/');
        return [.. Routes.Where(route =>
            (string.IsNullOrWhiteSpace(method) || string.Equals(route.Method, method.Trim(), StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(trimmedPrefix) || route.Template.StartsWith(trimmedPrefix, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(text)
                || route.Template.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)
                || route.Summary?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true))];
    }

    /// <summary>
    /// Finds the route a request would reach. The path may start with <c>/</c> and end with <c>/</c>, and a <c>?query</c> is ignored.
    /// </summary>
    /// <returns>The match, or <see langword="null"/> when no route has that method and matches the path.</returns>
    public ApiRouteMatch? Match(string method, string path)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        return Match(method, ApiRoutePath.Split(path).Path);
    }

    internal ApiRouteMatch? Match(string method, PathString decodedPath) => Candidates(decodedPath, method).FirstOrDefault();

    /// <summary>Finds every route whose template matches <paramref name="path"/>, whatever its method, most specific first.</summary>
    public IReadOnlyList<ApiRouteInfo> MatchAnyMethod(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return MatchAnyMethod(ApiRoutePath.Split(path).Path);
    }

    internal IReadOnlyList<ApiRouteInfo> MatchAnyMethod(PathString decodedPath) => [.. Candidates(decodedPath, null).Select(static match => match.Route)];

    /// <summary>
    /// Ranks the routes nearest to a path that matched nothing: routes with the same method first, then the closest first
    /// segment, the closest remaining segments and the template. Routes unrelated to the path are left out.
    /// </summary>
    public IReadOnlyList<ApiRouteInfo> Suggest(string method, string path, int count = 5)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        return Suggest(method, ApiRoutePath.Split(path).Path, count);
    }

    internal IReadOnlyList<ApiRouteInfo> Suggest(string method, PathString decodedPath, int count)
    {
        var segments = ApiRoutePath.Segments(decodedPath);
        if (segments.Length == 0 || count <= 0)
        {
            return [];
        }

        var first = Comparable(segments[0]);
        var threshold = Math.Max(3, first.Length / 2);
        return [.. _entries
            .Select(entry => (entry, Score: Score(entry.Info.Template, segments)))
            .Where(candidate => candidate.Score.FirstSegment <= threshold)
            .OrderBy(candidate => string.Equals(candidate.entry.Info.Method, method, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(candidate => candidate.Score.FirstSegment)
            .ThenBy(candidate => candidate.Score.Total)
            .ThenBy(candidate => candidate.entry.Info.Template, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.entry.Info.Method, StringComparer.Ordinal)
            .Select(static candidate => candidate.entry.Info)
            .Take(count)];
    }

    /// <summary>Lists the inputs of <paramref name="route"/> and the JSON schema of its request body.</summary>
    /// <param name="route">A route from <see cref="Routes"/>.</param>
    /// <param name="schemas">Optional schema generator; defaults to one with the default serializer options.</param>
    public ApiRouteDetails Describe(ApiRouteInfo route, OperationSchemaGenerator? schemas = null)
    {
        ArgumentNullException.ThrowIfNull(route);

        var parameters = new List<(ApiRouteParameter Parameter, int Order)>();
        Type? bodyType = null;
        var hasBody = false;
        var bodyRequired = false;
        foreach (var group in route.Description.ParameterDescriptions.Where(static parameter => !string.IsNullOrWhiteSpace(parameter.Name)).GroupBy(static parameter => parameter.Name, StringComparer.OrdinalIgnoreCase))
        {
            var members = group.Select(parameter => (Parameter: parameter, Source: SourceName(parameter))).Where(static member => member.Source is not null).ToArray();
            if (members.Length == 0)
            {
                continue;
            }

            if (members.Any(static member => member.Source == "body"))
            {
                var body = members.First(static member => member.Source == "body").Parameter;
                hasBody = true;
                bodyType = body.Type ?? typeof(JsonElement);
                bodyRequired = IsBodyRequired(body);
                parameters.Add((new ApiRouteParameter("body", "body", OperationTypeNames.Format(bodyType), bodyRequired), 3));
                continue;
            }

            var chosen = members.FirstOrDefault(static member => member.Source == "path");
            chosen = chosen.Parameter is null ? members[0] : chosen;
            var required = chosen.Source == "path" || members.All(static member => member.Parameter.IsRequired);
            var order = chosen.Source switch { "path" => 0, "query" => 1, _ => 2 };
            parameters.Add((new ApiRouteParameter(chosen.Parameter.Name, chosen.Source!, OperationTypeNames.Format(chosen.Parameter.Type ?? typeof(string)), required), order));
        }

        JsonElement? schema = null;
        if (hasBody)
        {
            using var document = (schemas ??= _schemas ??= new OperationSchemaGenerator()).GenerateTypeSchema(bodyType!);
            schema = document.RootElement.Clone();
        }

        return new ApiRouteDetails(
            route,
            [.. parameters.OrderBy(static entry => entry.Order).Select(static entry => entry.Parameter)],
            hasBody ? OperationTypeNames.Format(bodyType!) : null,
            schema)
        {
            BodyRequired = bodyRequired,
        };
    }

    internal static ApiParameterDescription? FindBody(ApiDescription description)
        => description.ParameterDescriptions.FirstOrDefault(static parameter => !string.IsNullOrWhiteSpace(parameter.Name) && SourceName(parameter) == "body");

    internal static bool IsBodyRequired(ApiParameterDescription body)
        => body.ParameterDescriptor?.BindingInfo?.EmptyBodyBehavior != EmptyBodyBehavior.Allow
            && (body.IsRequired || body.ModelMetadata?.IsRequired == true);

    private static string? SourceName(ApiParameterDescription parameter)
    {
        var source = parameter.Source;
        if (source == BindingSource.Path)
        {
            return "path";
        }

        if (source == BindingSource.Query)
        {
            return "query";
        }

        if (source == BindingSource.Body)
        {
            return "body";
        }

        if (source == BindingSource.Header)
        {
            return "header";
        }

        return null;
    }

    private IEnumerable<ApiRouteMatch> Candidates(PathString path, string? method)
    {
        return _entries
            .Where(entry => method is null || string.Equals(entry.Info.Method, method, StringComparison.OrdinalIgnoreCase))
            .Select(entry => (Entry: entry, Values: entry.TryMatch(path)))
            .Where(static candidate => candidate.Values is not null)
            .OrderBy(static candidate => candidate.Entry.Precedence)
            .ThenBy(static candidate => candidate.Entry.Info.Template, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static candidate => candidate.Entry.Info.Method, StringComparer.Ordinal)
            .Select(static candidate => new ApiRouteMatch(candidate.Entry.Info, candidate.Values!));
    }

    private static (int FirstSegment, int Total) Score(string template, string[] segments)
    {
        var templateSegments = ApiRoutePath.Segments(new PathString("/" + template));
        var first = templateSegments.Length > 0 && !templateSegments[0].StartsWith('{')
            ? Distance(Comparable(segments[0]), Comparable(templateSegments[0]))
            : int.MaxValue / 2;
        var total = Math.Abs(templateSegments.Length - segments.Length);
        for (var index = 0; index < Math.Min(templateSegments.Length, segments.Length); index++)
        {
            if (!templateSegments[index].StartsWith('{'))
            {
                total += Distance(Comparable(segments[index]), Comparable(templateSegments[index]));
            }
        }

        return (first, total);
    }

    // Compares singular and plural forms as equal, so "order" finds "Orders".
    private static string Comparable(string segment)
    {
        var lower = segment.ToLowerInvariant();
        return lower.Length > 3 && lower.EndsWith('s') ? lower[..^1] : lower;
    }

    private static int Distance(string left, string right)
    {
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var row = 1; row <= left.Length; row++)
        {
            var current = new int[right.Length + 1];
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                current[column] = Math.Min(
                    Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + (left[row - 1] == right[column - 1] ? 0 : 1));
            }

            previous = current;
        }

        return previous[right.Length];
    }

    private static string? ResolveSummary(ApiDescription description, IOperationDocumentationSource documentation)
    {
        var metadata = description.ActionDescriptor.EndpointMetadata ?? [];
        if (metadata.OfType<IEndpointSummaryMetadata>().LastOrDefault()?.Summary is { Length: > 0 } summary)
        {
            return summary;
        }

        var handler = (description.ActionDescriptor as ControllerActionDescriptor)?.MethodInfo ?? metadata.OfType<MethodInfo>().FirstOrDefault();
        return handler is null ? null : documentation.GetDocumentation(handler)?.Summary;
    }

    private sealed class Entry
    {
        private readonly TemplateMatcher? _matcher;
        private readonly RouteValueDictionary _defaults = [];
        private readonly (string Key, IRouteConstraint Constraint)[] _constraints;

        private Entry(ApiRouteInfo info, RouteTemplate? template, IInlineConstraintResolver? resolver)
        {
            Info = info;
            if (template is null)
            {
                _constraints = [];
                return;
            }

            foreach (var parameter in template.Parameters.Where(static parameter => parameter.DefaultValue is not null))
            {
                _defaults[parameter.Name!] = parameter.DefaultValue;
            }

            _matcher = new TemplateMatcher(template, _defaults);
            Precedence = RoutePrecedence.ComputeInbound(template);
            var constraints = new List<(string, IRouteConstraint)>();
            foreach (var parameter in template.Parameters)
            {
                foreach (var inline in parameter.InlineConstraints)
                {
                    try
                    {
                        if (resolver?.ResolveConstraint(inline.Constraint) is { } constraint)
                        {
                            constraints.Add((parameter.Name!, constraint));
                        }
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
                    {
                    }
                }
            }

            _constraints = [.. constraints];
        }

        public ApiRouteInfo Info { get; }

        public decimal Precedence { get; } = decimal.MaxValue;

        public static Entry Create(ApiRouteInfo info, IInlineConstraintResolver? resolver)
        {
            foreach (var candidate in new[] { info.ConstrainedTemplate, info.Template }.Distinct())
            {
                try
                {
                    return new Entry(info, TemplateParser.Parse(candidate), resolver);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                }
            }

            return new Entry(info, null, resolver);
        }

        public IReadOnlyDictionary<string, string>? TryMatch(PathString path)
        {
            if (_matcher is null)
            {
                return null;
            }

            var values = new RouteValueDictionary();
            if (!_matcher.TryMatch(path, values))
            {
                return null;
            }

            foreach (var (key, constraint) in _constraints)
            {
                if (!values.ContainsKey(key))
                {
                    continue;
                }

                try
                {
                    if (!constraint.Match(null, null, key, values, RouteDirection.IncomingRequest))
                    {
                        return null;
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    return null;
                }
            }

            return values.ToDictionary(static pair => pair.Key, static pair => Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        }
    }
}

/// <summary>Splits a user supplied request path into the decoded path and its raw query string.</summary>
internal static class ApiRoutePath
{
    public static (PathString Path, string Query) Split(string path)
    {
        var fragment = path.IndexOf('#', StringComparison.Ordinal);
        if (fragment >= 0)
        {
            path = path[..fragment];
        }

        var question = path.IndexOf('?', StringComparison.Ordinal);
        var query = question >= 0 ? path[(question + 1)..] : string.Empty;
        var segments = (question >= 0 ? path[..question] : path)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(static segment => Uri.UnescapeDataString(segment).Replace("/", "%2F", StringComparison.Ordinal));
        return (new PathString("/" + string.Join('/', segments)), query);
    }

    public static string[] Segments(PathString path) => (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
}
