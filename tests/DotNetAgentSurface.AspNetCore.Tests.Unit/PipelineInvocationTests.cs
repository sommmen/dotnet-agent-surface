using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.AspNetCore.Tests.Unit;

public sealed class PipelineInvocationTests
{
    [Fact]
    public async Task Pipeline_mode_serves_constrained_route_through_middleware_without_starting_the_host()
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options => options.Invocation = AspNetCoreInvocationMode.Pipeline)
            .Build();
        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_pipeline_items__id");
        var id = Guid.NewGuid();

        var result = await new OperationInvoker(app.Services).InvokeAsync(
            operation,
            new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(id) },
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
        Assert.Equal(200, response.StatusCode);
        using var body = JsonDocument.Parse(response.Body);
        Assert.Equal(id, body.RootElement.GetProperty("id").GetGuid());
        Assert.True(body.RootElement.GetProperty("hasAccessorContext").GetBoolean());
        Assert.Equal("yes", body.RootElement.GetProperty("middleware").GetString());
        Assert.False(app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested);
    }

    [Fact]
    public async Task Pipeline_mode_serves_controllers_through_legacy_mvc_routing()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services
            .AddMvc(options => options.EnableEndpointRouting = false)
            .AddApplicationPart(typeof(PipelineItemsController).Assembly);
        builder.Services.AddHttpContextAccessor();
        await using var app = builder.Build();
        app.UseMvc();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options => options.Invocation = AspNetCoreInvocationMode.Pipeline)
            .Build();
        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_pipeline_items__id");
        var id = Guid.NewGuid();

        var result = await new OperationInvoker(app.Services).InvokeAsync(
            operation,
            new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(id) },
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
        Assert.Equal(200, response.StatusCode);
        Assert.Contains(id.ToString(), response.Body);
    }

    [Fact]
    public async Task Pipeline_mode_authenticates_through_the_request_hook_and_real_middleware()
    {
        await using var app = CreateAuthenticatedApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options =>
            {
                options.Invocation = AspNetCoreInvocationMode.Pipeline;
                options.UseEndpointAuthorizationPolicy = false;
                options.ConfigureRequest = (http, context) =>
                {
                    if (context?.Credential is { } token)
                    {
                        http.Request.Headers.Authorization = $"Bearer {token}";
                    }

                    return ValueTask.CompletedTask;
                };
            })
            .Build();
        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_pipeline_me");
        var invoker = new OperationInvoker(app.Services);

        var authorized = await invoker.InvokeAsync(operation, invocationContext: new OperationInvocationContext(Credential: TestAuthenticationHandler.Token), cancellationToken: TestContext.Current.CancellationToken);
        var anonymous = await invoker.InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(authorized.Succeeded, authorized.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(authorized.Value);
        Assert.Equal(200, response.StatusCode);
        Assert.Contains("agent", response.Body);
        Assert.Equal(401, Assert.IsType<AspNetCoreEndpointResponse>(anonymous.Value).StatusCode);
    }

    [Fact]
    public async Task Direct_mode_exposes_the_invocation_principal_as_the_request_user()
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder().AddFromApiExplorer(app).Build();
        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_pipeline_whoami");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "direct-user")], "test"));

        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, invocationContext: new OperationInvocationContext(principal), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("direct-user", Assert.IsType<AspNetCoreEndpointResponse>(result.Value).Body);
    }

    internal static WebApplication CreateAuthenticatedApplication() => CreatePipelineApplication(
        builder =>
        {
            builder.Services.AddAuthentication(TestAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, null);
            builder.Services.AddAuthorization();
        },
        app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
        });

    internal static WebApplication CreatePipelineApplication(Action<WebApplicationBuilder>? configureServices = null, Action<WebApplication>? configurePipeline = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(PipelineItemsController).Assembly);
        builder.Services.AddHttpContextAccessor();
        configureServices?.Invoke(builder);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items["middleware"] = "yes";
            await next(context);
        });
        app.UseRouting();
        configurePipeline?.Invoke(app);
        app.MapControllers();
        return app;
    }
}

public sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string Token = "good-token";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers.Authorization.ToString() != $"Bearer {Token}")
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "agent")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

[ApiController]
[Route("pipeline")]
public sealed class PipelineIdentityController : ControllerBase
{
    [Authorize]
    [HttpGet("me")]
    public IActionResult Me() => Ok(new { name = User.Identity?.Name });

    [HttpGet("whoami")]
    public IActionResult WhoAmI() => Ok(new { name = User.Identity?.Name });
}

[ApiController]
[Route("pipeline/items")]
public sealed class PipelineItemsController(IHttpContextAccessor accessor) : ControllerBase
{
    [HttpGet("{id:guid}")]
    public IActionResult GetById(Guid id) => Ok(new
    {
        id,
        hasAccessorContext = accessor.HttpContext is not null,
        middleware = HttpContext.Items["middleware"] as string ?? "no",
    });
}
