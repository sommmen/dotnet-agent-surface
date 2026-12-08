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
using Microsoft.AspNetCore.Mvc.Controllers;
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
    public async Task Pipeline_mode_disposes_the_request_scope_and_runs_response_callbacks()
    {
        var tracker = new ScopeTracker();
        await using var app = CreatePipelineApplication(builder =>
        {
            builder.Services.AddSingleton(tracker);
            builder.Services.AddScoped<TrackedScopedService>();
        });
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options => options.Invocation = AspNetCoreInvocationMode.Pipeline)
            .Build();
        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_pipeline_scope");

        var result = await new OperationInvoker(app.Services).InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(1, tracker.Created);
        Assert.Equal(1, tracker.Disposed);
        Assert.Equal(["starting", "completed"], tracker.Callbacks);
    }

    [Theory]
    [InlineData(AspNetCoreInvocationMode.Pipeline)]
    [InlineData(AspNetCoreInvocationMode.Direct)]
    public async Task Route_values_with_spaces_and_non_ascii_round_trip_exactly(AspNetCoreInvocationMode mode)
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options => options.Invocation = mode)
            .Build();
        var operation = catalog.Operations.Single(candidate => candidate.Name == "aspnet_get_pipeline_echo__value");
        const string value = "a b é ü%20";

        var result = await new OperationInvoker(app.Services).InvokeAsync(
            operation,
            new Dictionary<string, JsonElement> { ["value"] = JsonSerializer.SerializeToElement(value) },
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(value, Assert.IsType<AspNetCoreEndpointResponse>(result.Value).Json?.GetProperty("value").GetString());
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
        Assert.False(anonymous.Succeeded);
        Assert.StartsWith("HTTP 401", anonymous.Error);

        var cli = new OperationCommandLineAdapter(catalog, invoker, invocationContext: new OperationInvocationContext(Credential: TestAuthenticationHandler.Token));
        Assert.Equal(0, (await cli.ExecuteAsync(["aspnetcore", "aspnet_get_pipeline_me"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(1, (await new OperationCommandLineAdapter(catalog, invoker).ExecuteAsync(["aspnetcore", "aspnet_get_pipeline_me"], TestContext.Current.CancellationToken)).ExitCode);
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

    [Fact]
    public async Task Category_name_and_include_factories_shape_the_catalog_with_unique_names()
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options =>
            {
                options.Invocation = AspNetCoreInvocationMode.Pipeline;
                options.Include = description => description.ActionDescriptor is ControllerActionDescriptor action && action.ControllerName == "PipelineItems";
                options.Category = description => $"api {OperationNaming.ToKebabCase(description.ActionDescriptor.RouteValues["controller"]!)}";
                options.Name = description => description.HttpMethod == "GET" ? "get" : "change";
            })
            .Build();

        Assert.Equal(
            ["api pipeline-items change", "api pipeline-items change-2", "api pipeline-items get", "api pipeline-items get-2"],
            catalog.Operations.Select(operation => $"{operation.Category} {operation.Name}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Http_verbs_map_to_safety_levels_and_hints_enforced_by_the_command_line()
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options =>
            {
                options.Invocation = AspNetCoreInvocationMode.Pipeline;
                options.Include = description => description.ActionDescriptor is ControllerActionDescriptor action && action.ControllerName == "PipelineItems";
                options.Category = _ => "items";
                options.Name = description => ((ControllerActionDescriptor)description.ActionDescriptor).ActionName.ToLowerInvariant();
            })
            .Build();
        var get = catalog.Operations.Single(operation => operation.Name == "getbyid");
        var create = catalog.Operations.Single(operation => operation.Name == "create");
        var delete = catalog.Operations.Single(operation => operation.Name == "delete");
        Assert.Equal((AgentSafetyLevel.Safe, true), (get.SafetyLevel, get.Hints.ReadOnly));
        Assert.Equal(AgentSafetyLevel.Confirm, create.SafetyLevel);
        Assert.Equal((AgentSafetyLevel.Dangerous, true), (delete.SafetyLevel, delete.Hints.Destructive));

        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services));
        var id = Guid.NewGuid().ToString();
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.Equal(1, (await adapter.ExecuteAsync(["items", "create", "--body", "{\"value\":\"x\"}"], cancellationToken)).ExitCode);
        Assert.Equal(0, (await adapter.ExecuteAsync(["items", "create", "--body", "{\"value\":\"x\"}", "--confirm"], cancellationToken)).ExitCode);
        Assert.Equal(1, (await adapter.ExecuteAsync(["items", "delete", "--id", id, "--confirm"], cancellationToken)).ExitCode);
        Assert.Equal(0, (await adapter.ExecuteAsync(["items", "delete", "--id", id, "--confirm", "--yes"], cancellationToken)).ExitCode);
    }

    [Fact]
    public async Task Typed_parameters_are_required_and_typed_on_the_command_line()
    {
        await using var app = CreatePipelineApplication();
        var adapter = new OperationCommandLineAdapter(CreateShapedCatalog(app), new OperationInvoker(app.Services));
        var cancellationToken = TestContext.Current.CancellationToken;

        var operation = CreateShapedCatalog(app).Operations.Single(candidate => candidate.Name == "getbyid");
        var id = Assert.Single(operation.Parameters, parameter => !parameter.IsAmbient);
        Assert.Equal((typeof(Guid), true), (id.ParameterType, id.IsRequired));
        Assert.Equal(2, (await adapter.ExecuteAsync(["items", "getbyid"], cancellationToken)).ExitCode);
    }

    [Fact]
    public async Task Query_parameters_send_complex_lists_as_one_json_value_and_scalar_lists_as_repeated_keys()
    {
        await using var app = CreatePipelineApplication();
        var catalog = CreateShapedCatalog(app);
        var operation = catalog.Operations.Single(candidate => candidate.Name == "search");
        Assert.Equal(typeof(int?), operation.Parameters.Single(parameter => parameter.Name == "Page").ParameterType);
        Assert.Equal(typeof(PipelineColor?), operation.Parameters.Single(parameter => parameter.Name == "Color").ParameterType);
        Assert.All(operation.Parameters.Where(parameter => !parameter.IsAmbient), parameter => Assert.False(parameter.IsRequired));
        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services), new DotNetAgentSurface.CommandLine.JsonAgentOutputRenderer());

        var result = await adapter.ExecuteAsync(
            ["items", "search", "--filter", "[{\"key\":\"code\",\"operator\":\"==\",\"value\":\"NL\"}]", "--ids", "1", "--ids", "2", "--page", "3", "--color", "blue", "--output", "json"],
            TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Error);
        using var output = JsonDocument.Parse(result.Output);
        var query = output.RootElement.GetProperty("Body");
        string[] Values(string key) => query.GetProperty(key).EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(["[{\"key\":\"code\",\"operator\":\"==\",\"value\":\"NL\"}]"], Values("filter"));
        Assert.Equal(["1", "2"], Values("ids"));
        Assert.Equal(["3"], Values("page"));
        Assert.Equal(["Blue"], Values("color"));
    }

    [Fact]
    public async Task Error_status_fails_the_command_with_status_body_and_hint()
    {
        await using var app = CreateAuthenticatedApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options =>
            {
                options.Invocation = AspNetCoreInvocationMode.Pipeline;
                options.UseEndpointAuthorizationPolicy = false;
                options.DescribeFailure = response => response.StatusCode == 401 ? "Pass --token." : null;
            })
            .Build();
        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services));

        var result = await adapter.ExecuteAsync(["aspnetcore", "aspnet_get_pipeline_me"], TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.StartsWith("HTTP 401 Unauthorized", result.Error);
        Assert.Contains("Pass --token.", result.Error);
    }

    [Fact]
    public async Task Successful_json_responses_expose_a_structured_body_and_error_status_can_be_returned()
    {
        await using var app = CreateAuthenticatedApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options =>
            {
                options.Invocation = AspNetCoreInvocationMode.Pipeline;
                options.UseEndpointAuthorizationPolicy = false;
                options.FailOnErrorStatus = false;
            })
            .Build();
        var invoker = new OperationInvoker(app.Services);
        var whoami = catalog.Operations.Single(operation => operation.Name == "aspnet_get_pipeline_whoami");
        var me = catalog.Operations.Single(operation => operation.Name == "aspnet_get_pipeline_me");

        var ok = Assert.IsType<AspNetCoreEndpointResponse>((await invoker.InvokeAsync(whoami, cancellationToken: TestContext.Current.CancellationToken)).Value);
        var denied = await invoker.InvokeAsync(me, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(JsonValueKind.Object, ok.Json?.ValueKind);
        Assert.True(denied.Succeeded, denied.Error);
        Assert.Equal(401, Assert.IsType<AspNetCoreEndpointResponse>(denied.Value).StatusCode);
    }

    [Fact]
    public async Task Route_and_query_inputs_with_the_same_name_merge_into_one_input_sent_to_both()
    {
        await using var app = CreatePipelineApplication();
        var catalog = CreateConflictCatalog(app, []);
        var operation = catalog.Operations.Single(candidate => candidate.Name == "products");
        Assert.Equal(["storeId", "Term"], operation.Parameters.Where(parameter => !parameter.IsAmbient).Select(parameter => parameter.Name));
        var storeId = Guid.NewGuid();

        var result = await new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services), new DotNetAgentSurface.CommandLine.JsonAgentOutputRenderer())
            .ExecuteAsync(["conflicts", "products", "--store-id", storeId.ToString(), "--term", "pvc", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Error);
        using var output = JsonDocument.Parse(result.Output);
        var body = output.RootElement.GetProperty("Body");
        Assert.Equal(storeId, body.GetProperty("route").GetGuid());
        Assert.Equal(storeId, body.GetProperty("query").GetGuid());
        Assert.Equal("pvc", body.GetProperty("term").GetString());
    }

    [Fact]
    public async Task Query_inputs_repeated_by_a_query_model_and_a_route_collapse_into_one_input_each()
    {
        await using var app = CreatePipelineApplication();
        var skipped = new List<string>();
        var catalog = CreateConflictCatalog(app, skipped);
        Assert.DoesNotContain(skipped, reason => reason.Contains("search", StringComparison.Ordinal));
        var operation = catalog.Operations.Single(candidate => candidate.Name == "searchproducts");
        var inputs = operation.Parameters.Where(parameter => !parameter.IsAmbient).ToArray();
        Assert.Equal(1, inputs.Count(parameter => parameter.Name.Equals("categoryIds", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(typeof(Guid[]), inputs.Single(parameter => parameter.Name.Equals("categoryIds", StringComparison.OrdinalIgnoreCase)).ParameterType);
        var storeId = Assert.Single(inputs, parameter => parameter.Name.Equals("storeId", StringComparison.OrdinalIgnoreCase));
        Assert.True(storeId.IsRequired);
        var (store, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var result = await new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services), new DotNetAgentSurface.CommandLine.JsonAgentOutputRenderer())
            .ExecuteAsync(["conflicts", "searchproducts", "--store-id", store.ToString(), "--category-ids", first.ToString(), "--category-ids", second.ToString(), "--term", "pvc", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Error);
        using var output = JsonDocument.Parse(result.Output);
        var body = output.RootElement.GetProperty("Body");
        Assert.Equal(store, body.GetProperty("route").GetGuid());
        Assert.Equal(store, body.GetProperty("modelStoreId").GetGuid());
        Assert.Equal([first, second], body.GetProperty("categoryIds").EnumerateArray().Select(value => value.GetGuid()));
        Assert.Equal([first, second], body.GetProperty("modelCategoryIds").EnumerateArray().Select(value => value.GetGuid()));
        Assert.Equal(2, body.GetProperty("rawCategoryIdCount").GetInt32());
        Assert.Equal("pvc", body.GetProperty("term").GetString());
    }

    [Theory]
    [InlineData(AspNetCoreInvocationMode.Pipeline)]
    [InlineData(AspNetCoreInvocationMode.Direct)]
    public async Task An_action_with_conflicting_inputs_is_skipped_and_reported_without_failing_the_catalog(AspNetCoreInvocationMode mode)
    {
        await using var app = CreatePipelineApplication();
        var skipped = new List<string>();

        var catalog = CreateConflictCatalog(app, skipped, mode);

        Assert.Contains(catalog.Operations, operation => operation.Name == "products");
        Assert.DoesNotContain(catalog.Operations, operation => operation.Name == "ambiguous");
        var reason = Assert.Single(skipped);
        Assert.Contains("POST /pipeline/conflicts/ambiguous", reason);
        Assert.Contains("body", reason, StringComparison.OrdinalIgnoreCase);
    }

    private static OperationCatalog CreateConflictCatalog(WebApplication app, List<string> skipped, AspNetCoreInvocationMode mode = AspNetCoreInvocationMode.Pipeline) => new OperationCatalogBuilder()
        .AddFromApiExplorer(app, options =>
        {
            options.Invocation = mode;
            options.Include = description => description.ActionDescriptor is ControllerActionDescriptor action && action.ControllerName is "PipelineConflicts" or "PipelineTwoBodies";
            options.Category = _ => "conflicts";
            options.Name = description => ((ControllerActionDescriptor)description.ActionDescriptor).ActionName.ToLowerInvariant();
            options.OnSkipped = (description, reason) => skipped.Add($"{description.HttpMethod} /{description.RelativePath}: {reason}");
        })
        .Build();

    [Fact]
    public async Task Body_and_complex_query_inputs_expose_their_model_type_in_help_skill_and_schemas()
    {
        await using var app = CreatePipelineApplication();
        var catalog = CreateShapedCatalog(app);
        var create = catalog.Operations.Single(candidate => candidate.Name == "create");
        var search = catalog.Operations.Single(candidate => candidate.Name == "search");

        Assert.Equal(typeof(PipelinePayload), create.Parameters.Single(parameter => parameter.Name == "body").SchemaType);
        Assert.Equal(typeof(List<PipelineFilter>), search.Parameters.Single(parameter => parameter.Name == "Filter").SchemaType);

        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services), new ToonAgentOutputRenderer());
        var createHelp = (await adapter.ExecuteAsync(["items", "create", "--help"], TestContext.Current.CancellationToken)).Output;
        Assert.Contains("--body <json (PipelinePayload)>", createHelp);
        Assert.Contains("json (PipelinePayload: value)", createHelp);
        var searchHelp = (await adapter.ExecuteAsync(["items", "search", "--help"], TestContext.Current.CancellationToken)).Output;
        Assert.Contains("json (PipelineFilter[])", searchHelp);
        Assert.Contains("json (PipelineFilter[]: key, operator, value)", searchHelp);

        var output = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-{Guid.NewGuid():N}");
        try
        {
            new SkillReferenceGenerator().Generate(catalog, output);
            var commands = File.ReadAllText(Path.Combine(output, "references", "commands.md"));
            Assert.Contains("(json (PipelinePayload))", commands);
            Assert.Contains("(json (PipelineFilter[]))", commands);
            Assert.DoesNotContain('`' + "1", commands);
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }

        using var bodySchema = new OperationSchemaGenerator().GenerateInputSchema(create);
        Assert.True(bodySchema.RootElement.GetProperty("properties").GetProperty("body").GetProperty("properties").TryGetProperty("value", out _));
    }

    [Fact]
    public async Task A_json_dom_body_renders_as_plain_json_in_help_skill_and_schemas()
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options =>
            {
                options.Invocation = AspNetCoreInvocationMode.Pipeline;
                options.Include = description => description.ActionDescriptor is ControllerActionDescriptor action && action.ControllerName == "PipelineJsonPatch";
                options.Category = _ => "items";
                options.Name = description => ((ControllerActionDescriptor)description.ActionDescriptor).ActionName.ToLowerInvariant();
            })
            .Build();
        var patch = catalog.Operations.Single();

        Assert.Null(patch.Parameters.Single(parameter => parameter.Name == "body").SchemaType);

        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(app.Services), new ToonAgentOutputRenderer());
        var help = await adapter.ExecuteAsync(["items", "patch", "--help"], TestContext.Current.CancellationToken);
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("--body <json>", help.Output);

        var output = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-{Guid.NewGuid():N}");
        try
        {
            new SkillReferenceGenerator().Generate(catalog, output);
            var commands = File.ReadAllText(Path.Combine(output, "references", "commands.md"));
            Assert.Contains("--body` (json)", commands);
            Assert.DoesNotContain("JObject", commands);
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }

        using var schema = new OperationSchemaGenerator().GenerateInputSchema(patch);
        var body = schema.RootElement.GetProperty("properties").GetProperty("body");
        Assert.True(body.ValueKind == JsonValueKind.True || !body.TryGetProperty("properties", out _), body.GetRawText());
    }

    [Fact]
    public async Task Unshaped_body_input_also_carries_its_schema_type()
    {
        await using var app = CreatePipelineApplication();
        var catalog = new OperationCatalogBuilder()
            .AddFromApiExplorer(app, options => options.Invocation = AspNetCoreInvocationMode.Pipeline)
            .Build();
        var create = catalog.Operations.Single(candidate => candidate.Name == "aspnet_post_pipeline_items");

        Assert.Equal(typeof(PipelinePayload), create.Parameters.Single(parameter => parameter.Name == "body").SchemaType);
    }

    [Theory]
    [InlineData(AspNetCoreInvocationMode.Pipeline)]
    [InlineData(AspNetCoreInvocationMode.Direct)]
    public async Task Response_headers_are_always_on_the_response_and_reach_the_cli_result_only_with_the_headers_flag(AspNetCoreInvocationMode mode)
    {
        await using var app = CreatePipelineApplication();
        var catalog = CreateResponsesCatalog(app, mode, artifactDirectory: null);
        var operation = catalog.Operations.Single(candidate => candidate.Name == "headers");
        var invoker = new OperationInvoker(app.Services);

        var direct = await invoker.InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(direct.Succeeded, direct.Error);
        var response = Assert.IsType<AspNetCoreEndpointResponse>(direct.Value);
        Assert.Equal("5", response.Headers["X-Total-Count"]);
        Assert.Equal("a, b", response.Headers["x-multi"]);
        Assert.Contains("Content-Type", response.Headers.Keys);

        var adapter = new OperationCommandLineAdapter(catalog, invoker, new ToonAgentOutputRenderer());
        var without = await adapter.ExecuteAsync(["responses", "headers", "--output", "json"], TestContext.Current.CancellationToken);
        var with = await adapter.ExecuteAsync(["responses", "headers", "--headers", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, without.ExitCode);
        using var withoutJson = JsonDocument.Parse(without.Output);
        Assert.False(withoutJson.RootElement.TryGetProperty("Headers", out _));
        Assert.Equal(0, with.ExitCode);
        using var withJson = JsonDocument.Parse(with.Output);
        var headers = withJson.RootElement.GetProperty("Headers");
        Assert.Equal("5", headers.GetProperty("X-Total-Count").GetString());
        Assert.Equal("a, b", headers.GetProperty("X-Multi").GetString());
        Assert.Equal(["StatusCode", "ContentType", "Headers", "Body"], withJson.RootElement.EnumerateObject().Select(property => property.Name));
    }

    [Theory]
    [InlineData(AspNetCoreInvocationMode.Pipeline)]
    [InlineData(AspNetCoreInvocationMode.Direct)]
    public async Task Binary_bodies_are_written_to_the_artifact_directory_and_referenced_by_BodyFile(AspNetCoreInvocationMode mode)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-artifacts-{Guid.NewGuid():N}");
        try
        {
            await using var app = CreatePipelineApplication();
            var catalog = CreateResponsesCatalog(app, mode, directory);
            var invoker = new OperationInvoker(app.Services);

            var result = await invoker.InvokeAsync(catalog.Operations.Single(candidate => candidate.Name == "pdf"), cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.Succeeded, result.Error);
            var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
            Assert.Equal("application/pdf", response.ContentType);
            Assert.Equal(string.Empty, response.Body);
            Assert.Equal(4, response.ContentLength);
            Assert.NotNull(response.BodyFile);
            Assert.Equal(directory, Path.GetDirectoryName(response.BodyFile));
            Assert.EndsWith("report.pdf", response.BodyFile);
            Assert.Equal(new byte[] { 0, 1, 2, 255 }, await File.ReadAllBytesAsync(response.BodyFile, TestContext.Current.CancellationToken));

            var adapter = new OperationCommandLineAdapter(catalog, invoker, new ToonAgentOutputRenderer());
            var cli = await adapter.ExecuteAsync(["responses", "pdf", "--output", "json"], TestContext.Current.CancellationToken);

            Assert.Equal(0, cli.ExitCode);
            using var json = JsonDocument.Parse(cli.Output);
            Assert.Equal(["StatusCode", "ContentType", "BodyFile", "ContentLength"], json.RootElement.EnumerateObject().Select(property => property.Name));
            Assert.Equal(4, json.RootElement.GetProperty("ContentLength").GetInt64());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Binary_bodies_without_a_file_name_get_an_extension_from_the_content_type()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-artifacts-{Guid.NewGuid():N}");
        try
        {
            await using var app = CreatePipelineApplication();
            var catalog = CreateResponsesCatalog(app, AspNetCoreInvocationMode.Pipeline, directory);

            var result = await new OperationInvoker(app.Services).InvokeAsync(catalog.Operations.Single(candidate => candidate.Name == "bytes"), cancellationToken: TestContext.Current.CancellationToken);

            var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
            Assert.EndsWith(".bin", response.BodyFile);
            Assert.Equal(3, new FileInfo(response.BodyFile!).Length);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("xlsx", ".xlsx", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0xFF, 0xFE })]
    [InlineData("namedoctet", ".bin", new byte[] { 0xC3, 0x28, 0xFF })]
    public async Task Binary_media_types_that_merely_contain_a_text_marker_are_saved_as_files(string operation, string extension, byte[] expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-artifacts-{Guid.NewGuid():N}");
        try
        {
            await using var app = CreatePipelineApplication();
            var catalog = CreateResponsesCatalog(app, AspNetCoreInvocationMode.Pipeline, directory);

            var result = await new OperationInvoker(app.Services).InvokeAsync(catalog.Operations.Single(candidate => candidate.Name == operation), cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.Succeeded, result.Error);
            var response = Assert.IsType<AspNetCoreEndpointResponse>(result.Value);
            Assert.Equal(string.Empty, response.Body);
            Assert.NotNull(response.BodyFile);
            Assert.EndsWith(extension, response.BodyFile);
            Assert.Equal(expected, await File.ReadAllBytesAsync(response.BodyFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(null, 5, true)]
    [InlineData("", 5, true)]
    [InlineData("application/octet-stream", 0, true)]
    [InlineData("text/plain; charset=utf-8", 5, true)]
    [InlineData("application/json", 5, true)]
    [InlineData("application/json; charset=utf-8", 5, true)]
    [InlineData("application/problem+json", 5, true)]
    [InlineData("application/vnd.api+json", 5, true)]
    [InlineData("application/atom+xml", 5, true)]
    [InlineData("application/xml", 5, true)]
    [InlineData("application/javascript", 5, true)]
    [InlineData("application/x-www-form-urlencoded", 5, true)]
    [InlineData("application/yaml", 5, true)]
    [InlineData("application/x-yaml", 5, true)]
    [InlineData("application/vnd.foo+yaml", 5, true)]
    [InlineData("application/csv", 5, true)]
    [InlineData("application/html", 5, true)]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", 5, false)]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document", 5, false)]
    [InlineData("application/octet-stream; name=\"x.json\"", 5, false)]
    [InlineData("application/pdf", 5, false)]
    [InlineData("image/svg+png", 5, false)]
    public void Only_text_like_media_types_are_read_as_text(string? contentType, long length, bool expected)
    {
        Assert.Equal(expected, ApiEndpointTarget.IsText(contentType, length));
    }

    [Fact]
    public async Task Binary_error_bodies_name_the_saved_file_in_the_failure()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-artifacts-{Guid.NewGuid():N}");
        try
        {
            await using var app = CreatePipelineApplication();
            var catalog = CreateResponsesCatalog(app, AspNetCoreInvocationMode.Pipeline, directory);

            var result = await new OperationInvoker(app.Services).InvokeAsync(catalog.Operations.Single(candidate => candidate.Name == "binaryerror"), cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Contains("HTTP 500", result.Error);
            Assert.Contains("saved to", result.Error);
            Assert.Contains(directory, result.Error);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static OperationCatalog CreateResponsesCatalog(WebApplication app, AspNetCoreInvocationMode mode, string? artifactDirectory) => new OperationCatalogBuilder()
        .AddFromApiExplorer(app, options =>
        {
            options.Invocation = mode;
            options.ArtifactDirectory = artifactDirectory;
            options.Include = description => description.ActionDescriptor is ControllerActionDescriptor action && action.ControllerName == "PipelineResponses";
            options.Category = _ => "responses";
            options.Name = description => ((ControllerActionDescriptor)description.ActionDescriptor).ActionName.ToLowerInvariant();
        })
        .Build();

    private static OperationCatalog CreateShapedCatalog(WebApplication app) => new OperationCatalogBuilder()
        .AddFromApiExplorer(app, options =>
        {
            options.Invocation = AspNetCoreInvocationMode.Pipeline;
            options.Include = description => description.ActionDescriptor is ControllerActionDescriptor action && action.ControllerName == "PipelineItems";
            options.Category = _ => "items";
            options.Name = description => ((ControllerActionDescriptor)description.ActionDescriptor).ActionName.ToLowerInvariant();
        })
        .Build();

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

public sealed class ScopeTracker
{
    public int Created;
    public int Disposed;
    public List<string> Callbacks { get; } = [];
}

public sealed class TrackedScopedService : IAsyncDisposable
{
    private readonly ScopeTracker _tracker;

    public TrackedScopedService(ScopeTracker tracker)
    {
        _tracker = tracker;
        Interlocked.Increment(ref tracker.Created);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _tracker.Disposed);
        return ValueTask.CompletedTask;
    }
}

[ApiController]
[Route("pipeline")]
public sealed class PipelineIdentityController : ControllerBase
{
    [HttpGet("scope")]
    public IActionResult Scope([FromServices] TrackedScopedService service, [FromServices] ScopeTracker tracker)
    {
        Response.OnStarting(() =>
        {
            tracker.Callbacks.Add("starting");
            return Task.CompletedTask;
        });
        Response.OnCompleted(() =>
        {
            tracker.Callbacks.Add("completed");
            return Task.CompletedTask;
        });
        return Ok(new { scoped = service is not null });
    }

    [HttpGet("echo/{value}")]
    public IActionResult Echo(string value) => Ok(new { value });

    [Authorize]
    [HttpGet("me")]
    public IActionResult Me() => Ok(new { name = User.Identity?.Name });

    [HttpGet("whoami")]
    public IActionResult WhoAmI() => Ok(new { name = User.Identity?.Name });
}

[ApiController]
[Route("pipeline/conflicts")]
public sealed class PipelineConflictsController : ControllerBase
{
    [HttpGet("products/{storeId}")]
    public IActionResult Products(Guid storeId, [FromQuery] PipelineSearch search) => Ok(new { route = storeId, query = search.StoreId, term = search.Term });

    [HttpGet("search/{storeId:guid}")]
    public IActionResult SearchProducts([FromQuery] PipelineProductSearchRequest request, [FromQuery] Guid[]? categoryIds, [FromServices] IHttpContextAccessor accessor, [FromRoute] Guid storeId) => Ok(new
    {
        route = storeId,
        modelStoreId = request.StoreId,
        categoryIds,
        modelCategoryIds = request.CategoryIds,
        rawCategoryIdCount = accessor.HttpContext!.Request.Query["categoryIds"].Count,
        term = request.Term,
    });

}

[ApiExplorerSettings(IgnoreApi = false)]
[Route("pipeline/conflicts")]
public sealed class PipelineTwoBodiesController : ControllerBase
{
    [HttpPost("ambiguous")]
    public IActionResult Ambiguous([FromBody] PipelinePayload first, [FromBody] PipelinePayload second) => Ok();
}

public sealed class PipelineProductSearchRequest
{
    public Guid? StoreId { get; set; }

    public List<Guid>? CategoryIds { get; set; }

    public string? Term { get; set; }
}

public sealed class PipelineSearch
{
    public Guid? StoreId { get; set; }

    public string? Term { get; set; }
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

    [HttpGet("search")]
    public IActionResult Search([FromQuery] PipelineQuery query) => Ok(Request.Query.ToDictionary(
        pair => pair.Key.ToLowerInvariant(),
        pair => pair.Value.ToArray()));

    [HttpPost]
    public IActionResult Create([FromBody] PipelinePayload payload) => Ok(payload);

    [HttpDelete("{id:guid}")]
    public IActionResult Delete(Guid id) => NoContent();
}

[ApiController]
[Route("pipeline/jsonpatch")]
public sealed class PipelineJsonPatchController : ControllerBase
{
    [HttpPatch("{id:guid}")]
    public IActionResult Patch(Guid id, [FromBody] Newtonsoft.Json.Linq.JObject patch) => Ok(id);
}

[ApiController]
[Route("pipeline/responses")]
public sealed class PipelineResponsesController : ControllerBase
{
    [HttpGet("headers")]
    public IActionResult Headers()
    {
        Response.Headers["X-Total-Count"] = "5";
        Response.Headers.Append("X-Multi", "a");
        Response.Headers.Append("X-Multi", "b");
        return Ok(new { ok = true });
    }

    [HttpGet("pdf")]
    public IActionResult Pdf() => File(new byte[] { 0, 1, 2, 255 }, "application/pdf", "report.pdf");

    [HttpGet("bytes")]
    public IActionResult Bytes() => File(new byte[] { 1, 2, 3 }, "application/octet-stream");

    [HttpGet("xlsx")]
    public IActionResult Xlsx() => File(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0xFF, 0xFE }, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");

    [HttpGet("named-octet")]
    public IActionResult NamedOctet() => File(new byte[] { 0xC3, 0x28, 0xFF }, "application/octet-stream; name=\"x.json\"");

    [HttpGet("binary-error")]
    public IActionResult BinaryError()
    {
        Response.StatusCode = StatusCodes.Status500InternalServerError;
        return File(new byte[] { 9, 8 }, "application/octet-stream");
    }
}

public sealed record PipelinePayload(string Value);

public enum PipelineColor
{
    Red,
    Blue,
}

public sealed class PipelineFilter
{
    public string? Key { get; set; }

    public string? Operator { get; set; }

    public string? Value { get; set; }
}

public sealed class PipelineQuery
{
    public List<PipelineFilter>? Filter { get; set; }

    public List<int>? Ids { get; set; }

    public int? Page { get; set; }

    public PipelineColor? Color { get; set; }
}
