using System.Text.Json;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.AspNetCore.Tests.Unit;

public sealed class HttpCommandsTests
{
    private static readonly string[] Shortcuts = ["filter", "orderBy", "itemsPerPage"];

    private static WebApplication CreateApp(HttpCallCounter? counter = null, bool authenticated = false) => PipelineInvocationTests.CreatePipelineApplication(
        builder =>
        {
            builder.Services.AddSingleton(counter ?? new HttpCallCounter());
            if (authenticated)
            {
                builder.Services.AddAuthentication(TestAuthenticationHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, null);
                builder.Services.AddAuthorization();
            }
        },
        app =>
        {
            if (authenticated)
            {
                app.UseAuthentication();
                app.UseAuthorization();
            }
        });

    private static OperationCatalog CreateCatalog(WebApplication app, Action<ApiExplorerHttpCommandOptions>? configure = null) => new OperationCatalogBuilder()
        .AddApiExplorerHttpCommands(app, options =>
        {
            foreach (var shortcut in Shortcuts)
            {
                options.QueryShortcuts.Add(shortcut);
            }

            options.ArtifactDirectory = Path.Combine(Path.GetTempPath(), "dotnet-agent-surface-tests", Guid.NewGuid().ToString("N"));
            configure?.Invoke(options);
        })
        .Build();

    private static async Task<CommandLineExecutionResult> RunAsync(WebApplication app, OperationCatalog catalog, params string[] args)
        => await new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services), new ToonAgentOutputRenderer())
            .ExecuteAsync(args, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Root_help_lists_the_verb_and_route_commands_without_other_categories()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var result = await RunAsync(app, catalog, "--help");

        Assert.Equal(0, result.ExitCode);
        foreach (var command in new[] { "get", "post", "put", "patch", "delete", "routes", "route" })
        {
            Assert.Matches($"(?m)^  {command} ", result.Output);
        }

        Assert.Equal(["delete", "get", "patch", "post", "put", "route", "routes"], catalog.Operations.Select(operation => operation.Name).Order(StringComparer.Ordinal));
        Assert.All(catalog.Operations, operation => Assert.Null(operation.Category));
    }

    [Fact]
    public async Task Verb_help_shows_the_positional_path_flags_and_shortcuts()
    {
        await using var app = CreateApp();

        var get = await RunAsync(app, CreateCatalog(app), "get", "--help");
        var post = await RunAsync(app, CreateCatalog(app), "post", "--help");

        Assert.Equal(0, get.ExitCode);
        Assert.Contains("get <path> [--query <string[]>] [--filter <string>] [--order-by <string>] [--items-per-page <string>]", get.Output);
        Assert.DoesNotContain("--body", get.Output);
        Assert.Contains("--body", post.Output);
    }

    [Fact]
    public async Task Path_help_uses_a_neutral_example_by_default_and_the_configured_one_when_set()
    {
        await using var app = CreateApp();

        var neutral = await RunAsync(app, CreateCatalog(app), "get", "--help");
        var custom = await RunAsync(app, CreateCatalog(app, options => options.PathExample = "country/3fa85f64-5717-4562-b3fc-2c963f66afa6"), "get", "--help");

        Assert.Contains("for example order/{id} (with a concrete id) or /order?itemsPerPage=5; matched case-insensitively", neutral.Output);
        Assert.DoesNotContain("order/123", neutral.Output);
        Assert.Contains("for example country/3fa85f64-5717-4562-b3fc-2c963f66afa6; matched case-insensitively", custom.Output);
        Assert.DoesNotContain("order/{id}", custom.Output);
    }

    [Fact]
    public async Task Get_sends_the_concrete_path_with_any_case_slash_and_the_path_flag()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);
        var id = Guid.NewGuid();

        foreach (var args in new[]
                 {
                     new[] { "get", $"httpcmd/items/{id}" },
                     ["get", $"/HTTPCMD/Items/{id}/"],
                     ["get", "--path", $"httpcmd/items/{id}"],
                 })
        {
            var result = await RunAsync(app, catalog, args);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("StatusCode: 200", result.Output);
            Assert.Contains(id.ToString(), result.Output);
        }
    }

    [Fact]
    public async Task Get_merges_the_query_string_query_flags_and_shortcuts_with_encoding()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var result = await RunAsync(app, catalog, "get", "httpcmd/search?term=a b", "--query", "page=2", "--query", "flag", "--items-per-page", "5", "--order-by", "[{\"key\":\"a\"}]", "--output", "json");

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        var body = document.RootElement.GetProperty("Body");
        Assert.Equal("a b", body.GetProperty("term")[0].GetString());
        Assert.Equal("2", body.GetProperty("page")[0].GetString());
        Assert.Equal("", body.GetProperty("flag")[0].GetString());
        Assert.Equal("5", body.GetProperty("itemsperpage")[0].GetString());
        Assert.Equal("[{\"key\":\"a\"}]", body.GetProperty("orderby")[0].GetString());
    }

    [Fact]
    public async Task Post_requires_confirmation_before_matching_or_sending_anything()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app);

        var refused = await RunAsync(app, catalog, "post", "httpcmd/items", "--body", "{\"name\":\"x\"}");
        var refusedUnknown = await RunAsync(app, catalog, "post", "nope/nothing", "--body", "{}");
        var sent = await RunAsync(app, catalog, "post", "httpcmd/items", "--body", "{\"name\":\"x\"}", "--confirm");

        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("requires explicit confirmation", refused.Error);
        Assert.Equal(1, refusedUnknown.ExitCode);
        Assert.Equal(0, sent.ExitCode);
        Assert.Contains("x", sent.Output);
        Assert.Equal(1, counter.Posts);
    }

    [Fact]
    public async Task A_required_body_that_is_missing_is_a_usage_error_that_sends_nothing()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app);

        var missing = await RunAsync(app, catalog, "post", "httpcmd/items", "--confirm");
        var jsonNull = await RunAsync(app, catalog, "post", "httpcmd/items", "--body", "null", "--confirm");
        var sent = await RunAsync(app, catalog, "post", "httpcmd/items", "--body", "{\"name\":\"x\"}", "--confirm");

        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("POST httpcmd/items requires a request body (RouteIndexItem); pass --body @file.json. See `route post httpcmd/items`.", missing.Error);
        Assert.Equal(2, jsonNull.ExitCode);
        Assert.Equal(0, sent.ExitCode);
        Assert.Equal(1, counter.Posts);
    }

    [Fact]
    public async Task The_body_hint_names_the_route_command_with_its_category()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app, options => options.Category = "http");

        var missing = await RunAsync(app, catalog, "http", "post", "httpcmd/items", "--confirm");

        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("See `http route post httpcmd/items`.", missing.Error);
    }

    [Fact]
    public async Task A_body_for_a_route_that_takes_none_is_a_usage_error_that_sends_nothing()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app);
        var path = $"httpcmd/items/{Guid.NewGuid()}/cancel";

        var withBody = await RunAsync(app, catalog, "post", path, "--body", "{}", "--confirm");
        Assert.Equal(0, counter.Hits("cancel"));
        var without = await RunAsync(app, catalog, "post", path, "--confirm");

        Assert.Equal(2, withBody.ExitCode);
        Assert.Contains("POST httpcmd/items/{id}/cancel does not take a request body; drop --body. See `route post httpcmd/items/{id}/cancel`.", withBody.Error);
        Assert.Equal(1, counter.Hits("cancel"));
        Assert.Equal(0, without.ExitCode);
    }

    [Fact]
    public async Task An_optional_body_is_sent_with_or_without_the_flag()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app);

        var without = await RunAsync(app, catalog, "post", "httpcmd/optional", "--confirm");
        var with = await RunAsync(app, catalog, "post", "httpcmd/optional", "--body", "{\"name\":\"z\"}", "--confirm");

        Assert.Equal(0, without.ExitCode);
        Assert.Equal(0, with.ExitCode);
        Assert.Equal(2, counter.Hits("optional"));
    }

    [Fact]
    public async Task Route_shows_whether_the_body_is_required()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        foreach (var (path, expected) in new[] { ("httpcmd/items", true), ($"httpcmd/items/{Guid.NewGuid()}/cancel", false), ("httpcmd/optional", false) })
        {
            var result = await RunAsync(app, catalog, "route", "post", path, "--output", "json");

            Assert.Equal(0, result.ExitCode);
            using var document = JsonDocument.Parse(result.Output);
            Assert.Equal(expected, document.RootElement.GetProperty("BodyRequired").GetBoolean());
        }
    }
    [Fact]
    public async Task Delete_is_dangerous_and_needs_confirm_and_yes()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app);
        var path = $"httpcmd/items/{Guid.NewGuid()}";

        var confirmOnly = await RunAsync(app, catalog, "delete", path, "--confirm");
        Assert.Equal(0, counter.Deletes);
        var both = await RunAsync(app, catalog, "delete", path, "--confirm", "--yes");

        Assert.Equal(1, confirmOnly.ExitCode);
        Assert.Contains("--yes is also required", confirmOnly.Error);
        Assert.Equal(0, both.ExitCode);
        Assert.Contains("StatusCode: 204", both.Output);
        Assert.Equal(1, counter.Deletes);
    }

    [Fact]
    public async Task Put_and_patch_send_a_body_and_use_confirm_safety()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var put = await RunAsync(app, catalog, "put", $"httpcmd/items/{Guid.NewGuid()}", "--body", "{\"name\":\"y\"}", "--confirm");

        Assert.Equal(0, put.ExitCode);
        Assert.Contains("y", put.Output);
        Assert.Equal(AgentSafetyLevel.Confirm, catalog.Operations.Single(operation => operation.Name == "put").SafetyLevel);
        Assert.Equal(AgentSafetyLevel.Confirm, catalog.Operations.Single(operation => operation.Name == "patch").SafetyLevel);
        Assert.Equal(AgentSafetyLevel.Safe, catalog.Operations.Single(operation => operation.Name == "get").SafetyLevel);
    }

    [Fact]
    public async Task Unknown_routes_wrong_methods_and_constraint_mismatches_are_usage_errors_that_send_nothing()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app);

        var unknown = await RunAsync(app, catalog, "get", "httpcmdd/item/1");
        var constraint = await RunAsync(app, catalog, "get", "httpcmd/items/not-a-guid");
        var wrongMethod = await RunAsync(app, catalog, "put", "routeindex/items", "--confirm", "--body", "{}");

        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("No route matches GET /httpcmdd/item/1. Did you mean: GET httpcmd/items/{id:guid}", unknown.Error);
        Assert.Equal(2, constraint.ExitCode);
        Assert.Contains("httpcmd/items/{id:guid}", constraint.Error);
        Assert.Equal(2, wrongMethod.ExitCode);
        Assert.Contains("`routeindex/items` exists for GET, POST; not PUT.", wrongMethod.Error);
        Assert.Equal(0, counter.Total);
    }

    [Fact]
    public async Task An_error_status_from_the_controller_fails_the_call_with_exit_code_1()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var result = await RunAsync(app, catalog, "get", "httpcmd/missing");
        var tolerant = await RunAsync(app, CreateCatalog(app, options => options.FailOnErrorStatus = false), "get", "httpcmd/missing");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("HTTP 404", result.Error);
        Assert.Equal(0, tolerant.ExitCode);
        Assert.Contains("StatusCode: 404", tolerant.Output);
    }

    [Fact]
    public async Task Headers_and_binary_bodies_use_the_shared_response_shaping()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var headers = await RunAsync(app, catalog, "get", "httpcmd/headers", "--headers");
        var plain = await RunAsync(app, catalog, "get", "httpcmd/headers");
        var binary = await RunAsync(app, catalog, "get", "httpcmd/pdf");

        Assert.Contains("X-Total-Count", headers.Output);
        Assert.DoesNotContain("X-Total-Count", plain.Output);
        Assert.Equal(0, binary.ExitCode);
        Assert.Contains("BodyFile", binary.Output);
    }

    [Fact]
    public async Task ConfigureRequest_runs_for_every_request()
    {
        await using var app = CreateApp(authenticated: true);
        var catalog = CreateCatalog(app, options => options.ConfigureRequest = (http, context) =>
        {
            if (context?.Credential is { } token)
            {
                http.Request.Headers.Authorization = $"Bearer {token}";
            }

            return ValueTask.CompletedTask;
        });
        var invoker = new OperationInvoker(app.Services);

        var authorized = await new OperationCommandLineAdapter(catalog, invoker, new ToonAgentOutputRenderer(), new OperationInvocationContext(Credential: TestAuthenticationHandler.Token))
            .ExecuteAsync(["get", "pipeline/me"], TestContext.Current.CancellationToken);
        var anonymous = await RunAsync(app, catalog, "get", "pipeline/me");

        Assert.Equal(0, authorized.ExitCode);
        Assert.Contains("agent", authorized.Output);
        Assert.Equal(1, anonymous.ExitCode);
        Assert.Contains("HTTP 401", anonymous.Error);
    }

    [Fact]
    public async Task Routes_lists_filters_and_projects_rows()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var rows = await RunAsync(app, catalog, "routes", "routeindex", "--output", "json", "--full");
        var deletes = await RunAsync(app, catalog, "routes", "--method", "delete", "--prefix", "routeindex", "--output", "json");
        using var deleteDocument = JsonDocument.Parse(deletes.Output);
        var empty = await RunAsync(app, catalog, "routes", "zzz-nothing");

        Assert.Equal(0, rows.ExitCode);
        using var rowDocument = JsonDocument.Parse(rows.Output);
        var rowItems = rowDocument.RootElement.GetProperty("items");
        Assert.Contains(rowItems.EnumerateArray(), row => row.GetProperty("Method").GetString() == "GET" && row.GetProperty("Template").GetString() == "routeindex/items/{id}" && row.GetProperty("Safety").GetString() == "Safe");
        Assert.DoesNotContain(rowItems.EnumerateArray(), row => row.GetProperty("Template").GetString()!.Contains("hidden"));
        Assert.Equal(["DELETE"], deleteDocument.RootElement.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("Method").GetString()));
        Assert.Equal(0, empty.ExitCode);
    }

    [Fact]
    public async Task Route_describes_every_method_of_a_path_or_one_route()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app);

        var all = await RunAsync(app, catalog, "route", $"routeindex/items/{Guid.NewGuid()}", "--output", "json", "--full");
        var post = await RunAsync(app, catalog, "route", "post", "routeindex/items", "--output", "json");
        var unknown = await RunAsync(app, catalog, "route", "nope");
        var wrongMethod = await RunAsync(app, catalog, "route", "patch", "routeindex/items");

        Assert.Equal(0, all.ExitCode);
        using var allDocument = JsonDocument.Parse(all.Output);
        var allItems = allDocument.RootElement.GetProperty("items");
        var methods = allItems.EnumerateArray().Select(route => route.GetProperty("Method").GetString()).Order(StringComparer.Ordinal);
        Assert.Equal(["DELETE", "GET", "PUT"], methods);
        var get = allItems.EnumerateArray().Single(route => route.GetProperty("Method").GetString() == "GET");
        Assert.Equal("routeindex/items/{id:guid}", get.GetProperty("ConstrainedTemplate").GetString());
        var parameter = get.GetProperty("Parameters").EnumerateArray().Single();
        Assert.Equal(("id", "path", "Guid", true), (parameter.GetProperty("Name").GetString(), parameter.GetProperty("Source").GetString(), parameter.GetProperty("Type").GetString(), parameter.GetProperty("Required").GetBoolean()));

        Assert.Equal(0, post.ExitCode);
        using var postDocument = JsonDocument.Parse(post.Output);
        var route = postDocument.RootElement;
        Assert.Equal("RouteIndexItem", route.GetProperty("BodyType").GetString());
        Assert.True(route.GetProperty("BodySchema").GetProperty("properties").TryGetProperty("name", out _));
        Assert.Equal("post routeindex/items --body @body.json --confirm", route.GetProperty("Example").GetString());

        Assert.Equal(2, unknown.ExitCode);
        Assert.Equal(2, wrongMethod.ExitCode);
        Assert.Contains("exists for GET, POST; not PATCH", wrongMethod.Error);
    }

    [Fact]
    public async Task A_category_nests_the_commands_and_names_can_be_changed()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app, options =>
        {
            options.Category = "http";
            options.CommandName = name => name == "routes" ? "list-routes" : name;
        });
        var id = Guid.NewGuid();

        var result = await RunAsync(app, catalog, "http", "get", $"httpcmd/items/{id}");
        var routes = await RunAsync(app, catalog, "http", "list-routes", "httpcmd");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(id.ToString(), result.Output);
        Assert.Equal(0, routes.ExitCode);
        Assert.Contains("httpcmd/items", routes.Output);
    }

    [Fact]
    public async Task Verbs_and_route_commands_are_configurable()
    {
        await using var app = CreateApp();

        var catalog = CreateCatalog(app, options =>
        {
            options.Verbs.Clear();
            options.Verbs.Add("get");
            options.IncludeRouteCommands = false;
        });

        Assert.Equal(["get"], catalog.Operations.Select(operation => operation.Name));
    }

    [Theory]
    [InlineData("rx/1%3F/secret")]
    [InlineData("rx/1%23/secret")]
    public async Task An_encoded_query_or_fragment_character_cannot_reach_an_excluded_route(string path)
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app, ExcludeWebhooks);

        var result = await RunAsync(app, catalog, "get", path);

        Assert.Equal(0, counter.Hits("secret"));
        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public async Task An_encoded_query_character_stays_part_of_the_route_value()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app, ExcludeWebhooks);

        var result = await RunAsync(app, catalog, "get", "rx/a%3Fb", "--output", "json");

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        Assert.Equal("a?b", document.RootElement.GetProperty("Body").GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_more_specific_route_excluded_by_Include_is_not_reachable_through_a_broader_included_route()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app, ExcludeWebhooks);

        var broader = await RunAsync(app, catalog, "post", "rx/7", "--confirm");
        var excluded = await RunAsync(app, catalog, "post", "rx/webhooks", "--confirm");

        Assert.Equal(0, broader.ExitCode);
        Assert.Equal(1, counter.Hits("broad"));
        Assert.Equal(0, counter.Hits("webhook"));
        Assert.Equal(2, excluded.ExitCode);
        Assert.Contains("not exposed", excluded.Error);
    }

    [Fact]
    public async Task A_route_hidden_from_API_Explorer_is_not_reachable_through_a_broader_included_route()
    {
        var counter = new HttpCallCounter();
        await using var app = CreateApp(counter);
        var catalog = CreateCatalog(app, ExcludeWebhooks);

        var hidden = await RunAsync(app, catalog, "get", "rx/hidden");
        var normal = await RunAsync(app, catalog, "get", "rx/5");

        Assert.Equal(0, counter.Hits("hidden"));
        Assert.Equal(2, hidden.ExitCode);
        Assert.Equal(0, normal.ExitCode);
        Assert.Contains("StatusCode: 200", normal.Output);
    }

    [Fact]
    public async Task A_minimal_API_route_is_sent_and_a_route_ignored_with_metadata_is_not()
    {
        await using var app = PipelineInvocationTests.CreatePipelineApplication(builder =>
        {
            builder.Services.AddSingleton(new HttpCallCounter());
            builder.Services.AddEndpointsApiExplorer();
        });
        app.MapGet("/rxmin/{id}", (string id) => Results.Ok(new { id }));
        app.MapGet("/rxmin/ignored", () => Results.Ok(new { ignored = true })).WithMetadata(new AgentSurfaceIgnoreAttribute());
        await app.StartAsync(TestContext.Current.CancellationToken);
        var catalog = CreateCatalog(app);

        var included = await RunAsync(app, catalog, "get", "rxmin/3");
        var ignored = await RunAsync(app, catalog, "get", "rxmin/ignored");

        Assert.True(included.ExitCode == 0, included.Error);
        Assert.Contains("StatusCode: 200", included.Output);
        Assert.Equal(2, ignored.ExitCode);
    }

    [Fact]
    public async Task Routes_and_route_do_not_list_excluded_or_hidden_endpoints()
    {
        await using var app = CreateApp();
        var catalog = CreateCatalog(app, ExcludeWebhooks);

        var routes = await RunAsync(app, catalog, "routes", "--prefix", "rx", "--output", "json");
        var route = await RunAsync(app, catalog, "route", "get", "rx/hidden");

        Assert.Equal(0, routes.ExitCode);
        Assert.Contains("rx/{id}", routes.Output);
        foreach (var excluded in new[] { "secret", "webhooks", "hidden" })
        {
            Assert.DoesNotContain(excluded, routes.Output);
            Assert.DoesNotContain(excluded, route.Output);
        }
    }

    private static void ExcludeWebhooks(ApiExplorerHttpCommandOptions options)
        => options.Include = description => description.RelativePath?.StartsWith("rx/webhooks", StringComparison.OrdinalIgnoreCase) != true;

    [Fact]
    public async Task Shortcuts_that_collide_with_built_in_parameters_are_rejected()
    {
        await using var app = CreateApp();

        Assert.Throws<ArgumentException>(() => CreateCatalog(app, options => options.QueryShortcuts.Add("Query")));
    }
}

public sealed class HttpCallCounter
{
    private int _posts;
    private int _deletes;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _hits = new();

    public int Posts => _posts;

    public int Deletes => _deletes;

    public int Total => _posts + _deletes;

    public void Post() => Interlocked.Increment(ref _posts);

    public void Delete() => Interlocked.Increment(ref _deletes);

    public void Hit(string name) => _hits.AddOrUpdate(name, 1, static (_, count) => count + 1);

    public int Hits(string name) => _hits.GetValueOrDefault(name);
}

[ApiController]
[Route("httpcmd")]
public sealed class HttpCommandsController(HttpCallCounter counter) : ControllerBase
{
    [HttpGet("items/{id:guid}")]
    public IActionResult Get(Guid id) => Ok(new { id });

    [HttpGet("search")]
    public IActionResult Search() => Ok(Request.Query.ToDictionary(pair => pair.Key.ToLowerInvariant(), pair => pair.Value.ToArray()));

    [HttpPost("items")]
    public IActionResult Create([FromBody] RouteIndexItem item)
    {
        counter.Post();
        return Ok(item);
    }

    [HttpPut("items/{id:guid}")]
    public IActionResult Replace(Guid id, [FromBody] RouteIndexItem item) => Ok(item);

    [HttpPost("items/{id:guid}/cancel")]
    public IActionResult Cancel(Guid id)
    {
        counter.Hit("cancel");
        return Ok(new { id });
    }

    [HttpPost("optional")]
    public IActionResult Optional([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RouteIndexItem? item)
    {
        counter.Hit("optional");
        return Ok(item);
    }

    [HttpDelete("items/{id:guid}")]
    public IActionResult Remove(Guid id)
    {
        counter.Delete();
        return NoContent();
    }

    [HttpGet("missing")]
    public IActionResult Missing() => NotFound();

    [HttpGet("headers")]
    public IActionResult Headers()
    {
        Response.Headers["X-Total-Count"] = "5";
        return Ok(new { ok = true });
    }

    [HttpGet("pdf")]
    public IActionResult Pdf() => File(new byte[] { 0, 1, 2, 255 }, "application/pdf", "report.pdf");
}

[ApiController]
[Route("rx")]
public sealed class RxController(HttpCallCounter counter) : ControllerBase
{
    [HttpGet("{id}")]
    public IActionResult Get(string id) => Ok(new { id });

    [HttpPost("{id}")]
    public IActionResult Post(string id)
    {
        counter.Hit("broad");
        return Ok(new { id });
    }

    [AgentSurfaceIgnore]
    [HttpGet("{id}/secret")]
    public IActionResult Secret(string id)
    {
        counter.Hit("secret");
        return Ok(new { id, secret = true });
    }

    [HttpPost("webhooks")]
    public IActionResult Webhook()
    {
        counter.Hit("webhook");
        return Ok(new { webhook = true });
    }

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("hidden")]
    public IActionResult Hidden()
    {
        counter.Hit("hidden");
        return Ok(new { hidden = true });
    }
}