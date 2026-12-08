# ASP.NET Core API Explorer

Back to the [README](../README.md).

Register the ASP.NET Core satellite after `AddEndpointsApiExplorer()` and map every route before resolving the catalog. The registration is lazy, so this is naturally true for routes mapped before `app.RunAgentSurfaceCliAsync` or a request that injects `OperationCatalog`.

```csharp
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddAgentSurfaceFromApiExplorer(catalog =>
    catalog.AddFromType<CustomerOperations>());

var app = builder.Build();
app.MapControllers();
app.MapGet("/health", () => Results.Ok());

return await app.RunAgentSurfaceCliAsync(args);
```

`AddAgentSurfaceFromApiExplorer` registers both `OperationCatalog` and `OperationInvoker`. API Explorer operations expose body, route, and query parameters, then invoke the mapped endpoint in-process; no Kestrel listener is started by `RunAgentSurfaceCliAsync`. API Explorer publishes Minimal API descriptions during host startup, so the runner also discovers otherwise-undescribed **parameterless** Minimal API routes from the mapped route data. Parameterized Minimal API operations require API Explorer descriptions and therefore are not available until ASP.NET Core has populated them. Hosts can check `AgentSurfaceCliInvocation.IsInProgress` from the current asynchronous flow while a CLI command is being dispatched; use a separate early host-construction signal for decisions made before the runner starts.

A request body and a complex query input are JSON values. With API Explorer's declared type they show as `json (<Model>)` in CLI help and the generated skill (for example `--body <json (CountryMutateModel)>`), and their input schema is the model's JSON schema, so agents see the request properties.

If an operation added through `configure` needs a service resolved from the application's `IServiceProvider` — for example an `IHubContext<THub>` for a `AddSignalRSendOperations` registration or a scoped service — use the overload that also passes the provider:

```csharp
builder.Services.AddAgentSurfaceFromApiExplorer((catalog, services) =>
{
    catalog.AddFromType<CustomerOperations>();
    catalog.AddSignalRSendOperations<ChatHub>(services.GetRequiredService<IHubContext<ChatHub>>());
});
```

The provider passed to `configure` is the application's root `IServiceProvider` (`RunAgentSurfaceCliAsync` passes `app.Services`); resolve scoped services through `services.CreateScope()` rather than resolving them directly from the root provider.

## Pipeline mode and catalog shaping

Pass `AspNetCoreApiExplorerOptions` to shape the catalog and run each request through the application's full middleware pipeline. Use it when the CLI should behave like a real request: authentication, authorization policies, localization, exception handling and `IHttpContextAccessor` all run. Call it after the pipeline and routes are configured:

```csharp
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

var catalog = new OperationCatalogBuilder()
    .AddFromType<JobOperations>()
    .AddFromApiExplorer(app, o =>
    {
        o.Invocation = AspNetCoreInvocationMode.Pipeline;
        o.UseEndpointAuthorizationPolicy = false; // the app's own middleware authenticates
        o.ConfigureRequest = (http, context) =>
        {
            if (context?.Credential is { } token)
            {
                http.Request.Headers.Authorization = $"Bearer {token}";
            }

            return ValueTask.CompletedTask;
        };
        o.Include = d => d.ActionDescriptor is ControllerActionDescriptor;
        o.Category = d => $"api {OperationNaming.ToKebabCase(d.ActionDescriptor.RouteValues["controller"]!)}";
        o.Name = d => OperationNaming.ToKebabCase(((ControllerActionDescriptor)d.ActionDescriptor).ActionName);
        o.DescribeFailure = r => r.StatusCode == 401 ? "Pass --token." : null;
    })
    .Build();
```

`AddAgentSurfaceFromApiExplorer(o => ..., configure)` takes the same options, and `RunAgentSurfaceCliAsync` applies them.

| Option | Default | Effect |
| --- | --- | --- |
| `Invocation` | `Direct` | `Direct` calls the matched route endpoint's delegate, without middleware. `Pipeline` builds the app's request pipeline once, on the first call, and never starts the host. The request path comes from the API description with route values substituted, so constrained routes (`{id:guid}`) and legacy `UseMvc` routing work. Requests carry `Host: localhost` and `Accept: application/json`. |
| `ConfigureRequest` | none | `Func<HttpContext, OperationInvocationContext?, ValueTask>` that runs before each request. It receives the trusted invocation context the host passed to the invoker or the `OperationCommandLineAdapter`. In direct mode `HttpContext.User` is also set to the invocation principal. |
| `UseEndpointAuthorizationPolicy` | `true` | Evaluates `[Authorize]` against `OperationInvocationContext.Principal` before the call. Turn it off when the pipeline authenticates the request itself. |
| `Include` | all | `Func<ApiDescription, bool>` filter. For a per-endpoint opt-out, put `[AgentSurfaceIgnore]` on a controller or action, or `.WithMetadata(new AgentSurfaceIgnoreAttribute())` on a minimal API endpoint; a marked endpoint is never cataloged, whatever `Include` returns. |
| `Category` | `aspnetcore` | `Func<ApiDescription, string>`; whitespace separates command levels (`api orders`). |
| `Name` | `aspnet_<method>_<path>` | `Func<ApiDescription, string>`; duplicates in one category get `-2`, `-3`. |
| `SafetyLevel` | by verb | `GET`/`HEAD` are `Safe` with the read-only hint, `DELETE` is `Dangerous` with the destructive hint (`--confirm --yes`), every other verb is `Confirm` (`--confirm`). Gated operations carry a `DangerousOperationConfirmationPolicy`. |
| `FailOnErrorStatus` | `true` | A non-2xx response fails the call (CLI exit code 1) with `HTTP <code> <reason>`, the body, and the `DescribeFailure` hint. |
| `DescribeFailure` | none | `Func<AspNetCoreEndpointResponse, string?>` that returns a hint for a failed response. |
| `ArtifactDirectory` | `%TEMP%/dotnet-agent-surface/artifacts` | Directory that receives response bodies that are not text or JSON. Created when missing. |
| `OnSkipped` | silent | `Action<ApiDescription, string>` called for an action that cannot become an operation, such as one with two bodies. The action is skipped; the rest of the catalog is still built. |

With options, parameters are typed from API Explorer. Scalars, enums and `Guid` become typed inputs, so `--help` shows their types and a missing required input exits with code 2. Optional value types are nullable. Route parameters are always required. A complex query value, or a list of complex values, is one JSON input and is sent as one query value, for example `--filter '[{"key":"code","operator":"==","value":"NL"}]'`. Lists of scalars are sent as repeated keys. Inputs reported more than once under the same name collapse into one: a route parameter also bound from the query keeps routing and is sent to the query once, and a query key bound by a model property and a parameter is sent once. `OnSkipped` reports only actions that still cannot be mapped, such as two bodies. The request body is the `body` input. A JSON response body is exposed as `AspNetCoreEndpointResponse.Json`, and renderers show it as structure.

`AspNetCoreEndpointResponse.Headers` always carries every response header (case-insensitive names, multiple values joined with `, `). The CLI result leaves them out; pass `--headers` to add a `Headers` object (sorted by name) next to `StatusCode` and `ContentType`. The flag sets `OperationInvocationContext.IncludeResponseHeaders`, which is also available to hosts that invoke operations directly.

A response body that is not text or JSON (any content type other than `text/*` or one containing `json`, `xml`, `javascript`, `x-www-form-urlencoded`, `yaml`, `csv` or `html`) is not decoded. It is written to `ArtifactDirectory`, named from the `Content-Disposition` file name or from the content type, with a timestamp and random prefix so downloads never collide. The result then carries `BodyFile` (the full path), `ContentType` and `ContentLength` (bytes) instead of `Body`, and a non-2xx binary response fails with a message that names the saved file.

Without options, `AddFromApiExplorer(apiExplorer, dataSources, services)` behaves as before: inputs are untyped JSON, every status is a successful result, and the category is `aspnetcore`.

## Generic HTTP commands

`AddApiExplorerHttpCommands` replaces hundreds of per-endpoint operations with seven generic commands that call any route in-process through the full middleware pipeline. The catalog stays tiny, so `--help` and the generated skill stay short however large the API is. The pipeline is built once on first use and the host is never started; call it after routes and middleware are configured. A request is only sent when its path resolves to an exposed route: the path is decoded once, matched against the routes that `Include`, `[AgentSurfaceIgnore]` and API Explorer leave in, and the endpoint the application's router then selects must be that same route, so a more specific excluded or hidden endpoint is never reached through a broader included one (exit 2).

```csharp
var catalog = new OperationCatalogBuilder()
    .AddApiExplorerHttpCommands(app, o =>
    {
        o.Include = d => d.ActionDescriptor is ControllerActionDescriptor;
        o.QueryShortcuts.Add("filter");
        o.QueryShortcuts.Add("orderBy");
        o.QueryShortcuts.Add("itemsPerPage");
        o.ConfigureRequest = (http, context) =>
        {
            if (context?.Credential is { } token)
            {
                http.Request.Headers.Authorization = $"Bearer {token}";
            }

            return ValueTask.CompletedTask;
        };
        o.DescribeFailure = r => r.StatusCode == 401 ? "Pass --token." : null;
    })
    .Build();
```

```text
myapp get order/3fa85f64-5717-4562-b3fc-2c963f66afa6
myapp get "/order?itemsPerPage=5" --query search=acme --order-by '[{"key":"createdOn","direction":"desc"}]'
myapp post order --body @order.json --confirm
myapp put order/<id> --body - --confirm
myapp delete order/<id> --confirm --yes
myapp routes order --method post
myapp route order/<id>          # every method of the matching route
myapp route post order          # one route: parameters, body type and JSON schema
```

| Command | Arguments | Safety |
| --- | --- | --- |
| `get` | `<path> [--query k=v]... [--<shortcut> <value>]...` | `Safe`, read-only |
| `post`, `put`, `patch` | the same plus `--body <json>` (`@file` and `-` work) | `Confirm`: needs `--confirm` |
| `delete` | the same as `get` | `Dangerous`, destructive: needs `--confirm --yes` |
| `routes` | `[text] [--method M] [--prefix P]` | `Safe`; rows of method, template, summary, safety (`--fields` and `--full` work) |
| `route` | `<path>` or `<method> <path>` | `Safe`; template, constrained template, parameters (name, source, type, required), body type, `BodyRequired` and schema, safety, example |

The path is the first positional argument (`--path` also works), may start with `/`, may carry a `?query` and is matched case-insensitively. Query entries merge in this order: the `?query` of the path, each `--query k=v` (repeatable; `k` alone sends an empty value), then the shortcut flags. Every value is URL-encoded. A shortcut is a query key exposed as its own flag: `orderBy` becomes `--order-by` and is sent as `orderBy`. The confirmation gate runs before the path is matched, so a refused call never reaches the application. After the match, the request body is checked against the matched route: a route whose body is required (a non-nullable `[FromBody]` model or `[Required]`, unless `EmptyBodyBehavior.Allow`) needs `--body` and a route without a body parameter rejects `--body`, both with exit 2 and nothing sent; an optional body is accepted either way. `route <method> <path>` reports this as `BodyRequired`.

| Exit code | Meaning |
| --- | --- |
| `0` | The endpoint answered with a 2xx status. |
| `1` | The endpoint answered with an error status (`HTTP 404 Not Found` plus the body; disable with `FailOnErrorStatus = false`), a confirmation was missing, or the pipeline threw. |
| `2` | Usage error, nothing was sent: no route matches (the message lists up to 5 nearest `METHOD template` suggestions), the route exists for other methods only (for example "order/{id:guid} exists for GET, PUT; not POST."), a required argument is missing, a route that requires a body is called without `--body` ("POST Country requires a request body (CountryMutateModel); pass --body @file.json. See `route post Country`."), or `--body` is passed to a route that takes none. |

Options (`ApiExplorerHttpCommandOptions`): `ConfigureRequest`, `Include`, `SafetyLevel` (only what `routes` and `route` display; a verb command's gate is fixed), `FailOnErrorStatus`, `DescribeFailure` and `ArtifactDirectory` mean what they do in `AspNetCoreApiExplorerOptions`. `Category` is `null` by default, so the commands sit at the command-line root; set it (for example `http`) to nest them. `Verbs` selects the verb commands, `QueryShortcuts` adds query flags, `IncludeRouteCommands` turns `routes` and `route` off, `CommandName` renames a command, and `PathExample` replaces the neutral example in the `--path` help (for example `country/3fa85f64-5717-4562-b3fc-2c963f66afa6`). Responses, headers (`--headers`) and binary bodies (`BodyFile`) are shaped exactly as for `AddFromApiExplorer` in pipeline mode.

### Route index

`ApiRouteIndex` is the matching engine behind the commands and is public for other hosts, for example to validate a path before sending it:

```csharp
var index = ApiRouteIndex.Create(app.Services, include: d => d.ActionDescriptor is ControllerActionDescriptor);
ApiRouteMatch? match = index.Match("POST", "/order/123/cancel?force=true"); // Route, RouteValues
IReadOnlyList<ApiRouteInfo> any = index.MatchAnyMethod("order/123");        // every method of the template
IReadOnlyList<ApiRouteInfo> near = index.Suggest("GET", "orders/1", 5);
IReadOnlyList<ApiRouteInfo> found = index.Search("order", method: "post", prefix: "order");
ApiRouteDetails details = index.Describe(match!.Route);                     // parameters, BodyType, BodySchema
```

Matching follows ASP.NET Core routing: literal segments are case-insensitive, inline constraints (`{id:guid}`) apply, and literal routes win over parameterized ones (`items/search` before `items/{id}`). `[AgentSurfaceIgnore]` endpoints and descriptions rejected by `include` are not indexed. Summaries come from `EndpointSummary` metadata or the handler's XML documentation. The records are serializable and leave the `ApiDescription` out.
