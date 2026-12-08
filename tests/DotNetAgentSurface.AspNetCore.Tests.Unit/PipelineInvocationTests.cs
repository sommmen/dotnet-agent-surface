using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
