using System.Text.Json;
using System.Security.Claims;
using DotNetAgentSurface.AspNetCore;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.AspNetCore.Tests.Unit;

public sealed class ApiExplorerRegistrationTests
{
    [Fact]
    public async Task Discovers_minimal_and_mvc_endpoints_and_invokes_anonymous_endpoint()
    {
        await using var app = CreateApplication();
        app.MapPost("/minimal", ([FromBody] Payload payload) => Results.Ok(new { value = payload.Value }));
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);

        var catalog = Register(app);
        Assert.Contains(catalog.Operations, operation => operation.Name == "aspnet_post_minimal");
        Assert.Contains(catalog.Operations, operation => operation.Name == "aspnet_get_controller");

        using var document = JsonDocument.Parse("{\"value\":\"ok\"}");
        var minimal = catalog.Operations.Single(operation => operation.Name == "aspnet_post_minimal");
        var result = await new OperationInvoker(app.Services).InvokeAsync(minimal, new Dictionary<string, JsonElement> { ["body"] = document.RootElement.Clone() }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
        Assert.True(response.StatusCode == 200, response.Body);
        Assert.Contains("ok", response.Body);
    }

    [Fact]
    public async Task Invokes_parameterized_minimal_api_endpoint_with_route_and_query_inputs()
    {
        await using var app = CreateApplication();
        app.MapGet("/items/{id}", (string id, [FromQuery] string q) => Results.Ok(new { id, q }));
        await app.StartAsync(TestContext.Current.CancellationToken);
        var catalog = Register(app);

        var operation = Assert.Single(catalog.Operations);
        Assert.Collection(
            operation.Parameters,
            parameter => Assert.Equal("id", parameter.Name),
            parameter => Assert.Equal("q", parameter.Name),
            parameter => Assert.Equal(typeof(OperationInvocationContext), parameter.ParameterType),
            parameter => Assert.True(parameter.IsCancellationToken));

        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, new Dictionary<string, JsonElement>
            {
                ["id"] = JsonSerializer.SerializeToElement("42"),
                ["q"] = JsonSerializer.SerializeToElement("hello world")
            }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
        Assert.Equal(200, response.StatusCode);
        Assert.Contains("\"id\":\"42\"", response.Body);
        Assert.Contains("\"q\":\"hello world\"", response.Body);
    }

    [Fact]
    public async Task Invokes_parameterized_mvc_endpoint_with_route_input()
    {
        await using var app = CreateApplication();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var catalog = Register(app);

        var operation = catalog.Operations.Single(o => o.Name == "aspnet_get_controller__id");
        Assert.Collection(
            operation.Parameters,
            parameter => Assert.Equal("id", parameter.Name),
            parameter => Assert.Equal(typeof(OperationInvocationContext), parameter.ParameterType),
            parameter => Assert.True(parameter.IsCancellationToken));

        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement("42") }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
        Assert.Equal(200, response.StatusCode);
        Assert.Contains("\"id\":\"42\"", response.Body);
    }

    [Fact]
    public async Task Invokes_mvc_controller_endpoint_whose_route_pattern_has_no_leading_slash()
    {
        // Controller route patterns (e.g. "controller") are reported by ApiExplorer/RouteEndpoint without a
        // leading '/', unlike minimal API routes. Assigning that raw text directly to HttpContext.Request.Path
        // previously threw ArgumentException ("The path in 'value' must start with '/'").
        await using var app = CreateApplication();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var catalog = Register(app);

        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_controller");
        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(200, Assert.IsType<AspNetCoreEndpointResponse>(result.Value).StatusCode);
    }

    [Fact]
    public async Task Fallback_registration_excludes_parameterized_minimal_api_endpoints()
    {
        // Parameterized endpoints like /items/{id} require route parameters from API Explorer descriptions.
        // The fallback mechanism only registers parameterless endpoints, so /items/{id} should not appear.
        // This test verifies that parameterized routes are omitted and don't mislead consumers.
        // We mark both endpoints ExcludeFromDescription() so ApiExplorer genuinely does not describe them,
        // forcing the test to exercise the fallback registration code path.
        await using var app = CreateApplication();
        app.MapGet("/items", () => Results.Ok(new { items = new[] { 1, 2, 3 } })).ExcludeFromDescription(); // Parameterless
        app.MapGet("/items/{id}", (string id) => Results.Ok(new { id })).ExcludeFromDescription(); // Parameterized (should be excluded)
        await app.StartAsync(TestContext.Current.CancellationToken);

        var catalog = Register(app);

        // /items (parameterless) should be registered via fallback since it has no route parameters
        var parameterless = catalog.Operations.FirstOrDefault(op => op.Name == "aspnet_get_items");
        Assert.NotNull(parameterless);

        // /items/{id} should NOT be registered via fallback because it has a route parameter
        // Verify by checking that no operation with a parameterized-route-like name is present
        var operation = Assert.Single(catalog.Operations);
        Assert.Equal("aspnet_get_items", operation.Name);
    }

    [Fact]
    public async Task Denies_authorized_endpoint_without_allowing_direct_handler_execution()
    {
        await using var app = CreateApplication();
        app.MapGet("/protected", () => Results.Ok("secret")).RequireAuthorization();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var catalog = Register(app);

        var operation = Assert.Single(catalog.Operations);
        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("authenticated caller", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Invokes_authorized_endpoint_with_authenticated_context()
    {
        await using var app = CreateApplication();
        app.MapGet("/protected", () => Results.Ok("secret")).RequireAuthorization();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var operation = Assert.Single(Register(app).Operations);
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));

        var result = await new OperationInvoker(app.Services)
            .InvokeAsync(operation, invocationContext: new OperationInvocationContext(principal), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("secret", Assert.IsType<AspNetCoreEndpointResponse>(result.Value).Body);
    }

    [Fact]
    public async Task Allows_anonymous_metadata_to_override_authorization()
    {
        await using var app = CreateApplication();
        app.MapGet("/public", () => Results.Ok("public")).RequireAuthorization().AllowAnonymous();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var operation = Assert.Single(Register(app).Operations);

        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("public", Assert.IsType<AspNetCoreEndpointResponse>(result.Value).Body);
    }

    [Fact]
    public async Task Evaluates_named_authorization_policy_against_forwarded_claims()
    {
        await using var app = CreateApplication();
        app.MapGet("/scoped", () => Results.Ok("scoped")).RequireAuthorization("scope");
        await app.StartAsync(TestContext.Current.CancellationToken);
        var operation = Assert.Single(Register(app).Operations);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("scope", "read")],
            "test"));

        var result = await new OperationInvoker(app.Services)
            .InvokeAsync(operation, invocationContext: new OperationInvocationContext(principal), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("scoped", Assert.IsType<AspNetCoreEndpointResponse>(result.Value).Body);
    }

    [Fact]
    public async Task Uses_handler_xml_summary_and_degrades_to_synthesized_text_for_undocumented_handlers()
    {
        await using var app = CreateApplication();
        app.MapGet("/documented", DocumentedHandlers.Handle);
        app.MapGet("/lambda", () => Results.Ok());
        app.MapGet("/hidden", DocumentedHandlers.HandleHidden).ExcludeFromDescription();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);

        var source = new HandlerDocumentationSource(
            typeof(DocumentedHandlers).GetMethod(nameof(DocumentedHandlers.Handle))!,
            typeof(DocumentedHandlers).GetMethod(nameof(DocumentedHandlers.HandleHidden))!,
            typeof(ControllerEndpoints).GetMethod(nameof(ControllerEndpoints.Get))!);
        var catalog = Register(app, builder => builder.UseDocumentation(source));
        string Description(string name) => catalog.Operations.Single(operation => operation.Name == name).Description;

        Assert.Equal("Documented: Handle.", Description("aspnet_get_documented"));
        Assert.Equal("Documented: HandleHidden.", Description("aspnet_get_hidden"));
        Assert.Equal("Documented: Get.", Description("aspnet_get_controller"));
        Assert.Equal("Invokes ASP.NET Core GET /lambda.", Description("aspnet_get_lambda"));
        Assert.Equal("Invokes ASP.NET Core GET /controller/{id}.", Description("aspnet_get_controller__id"));
    }

    [Fact]
    public async Task Keeps_synthesized_descriptions_without_a_documentation_source()
    {
        await using var app = CreateApplication();
        app.MapGet("/documented", DocumentedHandlers.Handle);
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);

        var catalog = Register(app);

        Assert.Equal("Invokes ASP.NET Core GET /documented.", catalog.Operations.Single(operation => operation.Name == "aspnet_get_documented").Description);
        Assert.Equal("Invokes ASP.NET Core GET /controller.", catalog.Operations.Single(operation => operation.Name == "aspnet_get_controller").Description);
        Assert.Empty(catalog.DocumentationDiagnostics);
    }
    [Fact]
    public async Task Ignores_actions_and_controllers_marked_with_AgentSurfaceIgnore_even_when_include_accepts_them()
    {
        await using var app = CreateApplication();
        app.MapControllers();
        app.MapGet("/ignored-minimal", () => Results.Ok()).WithMetadata(new AgentSurfaceIgnoreAttribute());
        app.MapGet("/kept-minimal", () => Results.Ok());
        await app.StartAsync(TestContext.Current.CancellationToken);

        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options => options.Include = _ => true)

            .Build();

        var names = catalog.Operations.Select(operation => operation.Name).ToArray();
        Assert.Contains("aspnet_get_ignore_sample_kept", names);
        Assert.Contains("aspnet_get_kept_minimal", names);
        Assert.DoesNotContain("aspnet_get_ignore_sample_hidden", names);
        Assert.DoesNotContain("aspnet_get_ignore_sample_hidden_class", names);
        Assert.DoesNotContain("aspnet_post_ignore_sample_hidden_class", names);
        Assert.DoesNotContain("aspnet_get_ignored_minimal", names);
    }

    [Fact]
    public async Task Ignores_marked_endpoints_in_the_unshaped_overload()
    {
        await using var app = CreateApplication();
        app.MapControllers();
        app.MapGet("/ignored-minimal", () => Results.Ok()).WithMetadata(new AgentSurfaceIgnoreAttribute());
        await app.StartAsync(TestContext.Current.CancellationToken);

        var names = Register(app).Operations.Select(operation => operation.Name).ToArray();

        Assert.Contains("aspnet_get_ignore_sample_kept", names);
        Assert.DoesNotContain("aspnet_get_ignore_sample_hidden", names);
        Assert.DoesNotContain("aspnet_get_ignore_sample_hidden_class", names);
        Assert.DoesNotContain("aspnet_get_ignored_minimal", names);
    }

    private static WebApplication CreateApplication()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddControllers().AddApplicationPart(typeof(ControllerEndpoints).Assembly);
        builder.Services.AddAuthorization(options =>
            options.AddPolicy("scope", policy => policy.RequireClaim("scope", "read")));
        return builder.Build();
    }

    private static OperationCatalog Register(WebApplication app, Action<OperationCatalogBuilder>? configure = null)
    {
        var builder = new OperationCatalogBuilder();
        configure?.Invoke(builder);
        return builder
        .AddFromApiExplorer(app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>(), app.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>(), app.Services)
        .Build();
    }

    private sealed class HandlerDocumentationSource(params System.Reflection.MethodInfo[] documented) : IOperationDocumentationSource
    {
        public OperationDocumentation? GetDocumentation(System.Reflection.MethodInfo method) => documented.Contains(method)
            ? new OperationDocumentation($"Documented: {method.Name}.", null, new Dictionary<string, string>(), null)
            : null;
    }

    private sealed record Payload(string Value);
}

[ApiController]
public sealed class ControllerEndpoints : ControllerBase
{
    [HttpGet("controller")]
    public IActionResult Get() => Ok();

    [HttpGet("controller/{id}")]
    public IActionResult GetById(string id) => Ok(new { id });
}
public static class DocumentedHandlers
{
    public static IResult Handle() => Results.Ok();

    public static IResult HandleHidden() => Results.Ok();
}

[ApiController]
public sealed class IgnoreSampleController : ControllerBase
{
    [HttpGet("ignore-sample/kept")]
    public IActionResult Kept() => Ok();

    [AgentSurfaceIgnore]
    [HttpGet("ignore-sample/hidden")]
    public IActionResult Hidden() => Ok();
}

[ApiController]
[AgentSurfaceIgnore]
public sealed class IgnoreSampleClassController : ControllerBase
{
    [HttpGet("ignore-sample/hidden-class")]
    public IActionResult Get() => Ok();

    [HttpPost("ignore-sample/hidden-class")]
    public IActionResult Post() => Ok();
}
