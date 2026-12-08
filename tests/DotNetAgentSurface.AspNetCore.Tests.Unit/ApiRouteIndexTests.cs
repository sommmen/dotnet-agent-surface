using System.Reflection;
using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;

namespace DotNetAgentSurface.AspNetCore.Tests.Unit;

public sealed class ApiRouteIndexTests
{
    private static ApiRouteIndex CreateIndex(WebApplication app, Func<Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription, bool>? include = null)
        => ApiRouteIndex.Create(
            app.Services,
            description => description.RelativePath!.StartsWith("routeindex", StringComparison.OrdinalIgnoreCase) && include?.Invoke(description) != false,
            documentation: new SummarySource());

    [Theory]
    [InlineData("routeindex/items")]
    [InlineData("/routeindex/items")]
    [InlineData("/ROUTEINDEX/Items/")]
    [InlineData("routeindex/items?page=2&x=a b")]
    public async Task Match_ignores_case_leading_and_trailing_slash_and_query(string path)
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();

        var match = CreateIndex(app).Match("get", path);

        Assert.NotNull(match);
        Assert.Equal(("GET", "routeindex/items"), (match.Route.Method, match.Route.Template));
    }

    [Fact]
    public async Task Match_captures_route_values_and_applies_inline_constraints()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();
        var index = CreateIndex(app);
        var id = Guid.NewGuid();

        var match = index.Match("GET", $"/routeindex/items/{id}");

        Assert.NotNull(match);
        Assert.Equal("routeindex/items/{id}", match.Route.Template);
        Assert.Equal("routeindex/items/{id:guid}", match.Route.ConstrainedTemplate);
        Assert.Equal(id.ToString(), match.RouteValues["ID"]);
        Assert.Null(index.Match("GET", "routeindex/items/not-a-guid"));
    }

    [Fact]
    public async Task Match_prefers_literal_routes_over_parameterized_ones()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();

        var match = CreateIndex(app).Match("GET", "routeindex/items/search");

        Assert.Equal("routeindex/items/search", match?.Route.Template);
    }

    [Fact]
    public async Task MatchAnyMethod_lists_every_method_of_the_matching_template()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();

        var routes = CreateIndex(app).MatchAnyMethod($"routeindex/items/{Guid.NewGuid()}");

        Assert.Equal(["DELETE", "GET", "PUT"], routes.Select(route => route.Method).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Suggest_ranks_near_misses_and_skips_unrelated_routes()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();
        var index = CreateIndex(app);

        var suggestions = index.Suggest("GET", "routeindexx/item/1");

        Assert.Contains(suggestions, route => route.Template == "routeindex/items/{id}");
        Assert.All(suggestions, route => Assert.StartsWith("routeindex", route.Template));
        Assert.Empty(index.Suggest("GET", "zzzzzzzzzzzz"));
        Assert.True(index.Suggest("GET", "routeindex/items", 2).Count <= 2);
    }

    [Fact]
    public async Task Search_filters_by_text_method_and_prefix()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();
        var index = CreateIndex(app);

        Assert.Equal(["routeindex/items/search"], index.Search("SEARCH").Select(route => route.Template));
        Assert.Equal(["DELETE"], index.Search(method: "delete", prefix: "/RouteIndex").Select(route => route.Method));
        Assert.Equal(["GET /routeindex/items"], index.Search("lists the items").Select(route => $"{route.Method} /{route.Template}"));
        Assert.Empty(index.Search(prefix: "nothing"));
        Assert.Equal(index.Routes, index.Search());
    }

    [Fact]
    public async Task Routes_are_ordered_skip_ignored_actions_and_carry_safety_and_summary()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();

        var routes = CreateIndex(app).Routes;

        Assert.DoesNotContain(routes, route => route.Template.Contains("hidden"));
        Assert.Equal(routes.OrderBy(route => route.Template, StringComparer.OrdinalIgnoreCase).ThenBy(route => route.Method, StringComparer.Ordinal), routes);
        Assert.Equal(AgentSafetyLevel.Safe, routes.Single(route => route.Method == "GET" && route.Template == "routeindex/items").SafetyLevel);
        Assert.Equal(AgentSafetyLevel.Confirm, routes.Single(route => route.Method == "POST").SafetyLevel);
        Assert.Equal(AgentSafetyLevel.Dangerous, routes.Single(route => route.Method == "DELETE").SafetyLevel);
        Assert.Equal("Lists the items.", routes.Single(route => route.Method == "GET" && route.Template == "routeindex/items").Summary);
        Assert.Null(routes.Single(route => route.Method == "POST").Summary);
    }

    [Fact]
    public async Task Describe_lists_parameters_and_the_body_schema()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();
        var index = CreateIndex(app);

        var post = index.Describe(index.Match("POST", "routeindex/items")!.Route);
        var put = index.Describe(index.Match("PUT", $"routeindex/items/{Guid.NewGuid()}")!.Route);
        var search = index.Describe(index.Match("GET", "routeindex/items/search")!.Route);

        Assert.Equal("RouteIndexItem", post.BodyType);
        var schema = Assert.IsType<JsonElement>(post.BodySchema);
        Assert.True(schema.GetProperty("properties").TryGetProperty("name", out _));
        Assert.Contains(new ApiRouteParameter("body", "body", "RouteIndexItem", true), post.Parameters);
        Assert.Contains(new ApiRouteParameter("id", "path", "Guid", true), put.Parameters);
        Assert.Equal("path", put.Parameters[0].Source);
        Assert.Equal("body", put.Parameters[^1].Source);
        Assert.Contains(new ApiRouteParameter("term", "query", "string", false), search.Parameters);
        Assert.Null(search.BodyType);
        Assert.Null(search.BodySchema);
    }

    [Fact]
    public async Task Route_records_serialize_without_the_api_description()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication();
        var index = CreateIndex(app);

        var json = JsonSerializer.Serialize(index.Describe(index.Match("GET", "routeindex/items")!.Route));

        Assert.DoesNotContain("Description\"", json);
        Assert.Contains("\"Method\":\"GET\"", json);
    }

    private sealed class SummarySource : IOperationDocumentationSource
    {
        public OperationDocumentation? GetDocumentation(MethodInfo method) => method.Name == nameof(RouteIndexController.List)
            ? new OperationDocumentation("Lists the items.", null, new Dictionary<string, string>(), null)
            : null;
    }
}

[ApiController]
[Route("routeindex/items")]
public sealed class RouteIndexController : ControllerBase
{
    [HttpGet]
    public IActionResult List() => Ok(Array.Empty<RouteIndexItem>());

    [HttpGet("{id:guid}")]
    public IActionResult Get(Guid id) => Ok(new { id });

    [HttpGet("search")]
    public IActionResult Find([FromQuery] string? term, [FromQuery] int? page) => Ok(new { term, page });

    [HttpPost]
    public IActionResult Create([FromBody] RouteIndexItem item) => Ok(item);

    [HttpPut("{id:guid}")]
    public IActionResult Replace(Guid id, [FromBody] RouteIndexItem item) => Ok(item);

    [HttpDelete("{id:guid}")]
    public IActionResult Remove(Guid id) => NoContent();

    [AgentSurfaceIgnore]
    [HttpGet("hidden")]
    public IActionResult Hidden() => Ok();
}

public sealed class RouteIndexItem
{
    public string? Name { get; set; }

    public int Quantity { get; set; }
}
