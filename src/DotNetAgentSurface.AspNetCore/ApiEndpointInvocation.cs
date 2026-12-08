using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.AspNetCore;

/// <summary>Where an <see cref="ApiEndpointInvocation"/> sends its request.</summary>
internal abstract class ApiEndpointTarget
{
    public abstract Task<AspNetCoreEndpointResponse> SendAsync(ApiEndpointRequest request, CancellationToken cancellationToken);

    protected static async Task<AspNetCoreEndpointResponse> ReadResponseAsync(HttpResponse response, MemoryStream body, CancellationToken cancellationToken)
    {
        body.Position = 0;
        using var reader = new StreamReader(body, Encoding.UTF8, leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return new AspNetCoreEndpointResponse(response.StatusCode, response.ContentType, text);
    }
}

/// <summary>Calls a route endpoint's request delegate directly, bypassing middleware.</summary>
internal sealed class DirectEndpointTarget(RouteEndpoint endpoint, IServiceProvider applicationServices, AspNetCoreApiExplorerOptions options) : ApiEndpointTarget
{
    public override async Task<AspNetCoreEndpointResponse> SendAsync(ApiEndpointRequest request, CancellationToken cancellationToken)
    {
        await using var scope = applicationServices.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = request.Method;
        context.Request.Path = request.Path;
        context.Request.QueryString = request.QueryString;
        context.RequestAborted = cancellationToken;
        foreach (var (name, value) in request.RouteValues)
        {
            context.Request.RouteValues[name] = value;
        }

        if (request.Body is { } body)
        {
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = new MemoryStream(body);
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        }

        if (request.Context?.Principal is { } principal)
        {
            context.User = principal;
        }

        context.SetEndpoint(endpoint);
        await using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        if (options.ConfigureRequest is { } configure)
        {
            await configure(context, request.Context).ConfigureAwait(false);
        }

        await endpoint.RequestDelegate!(context).ConfigureAwait(false);
        return await ReadResponseAsync(context.Response, responseBody, cancellationToken).ConfigureAwait(false);
    }

    private sealed class RequestBodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}

/// <summary>Sends requests through the application's middleware pipeline, built lazily once, without starting the host.</summary>
internal sealed class PipelineEndpointTarget(Lazy<RequestDelegate> pipeline, IServiceProvider applicationServices, AspNetCoreApiExplorerOptions options) : ApiEndpointTarget
{
    public override async Task<AspNetCoreEndpointResponse> SendAsync(ApiEndpointRequest request, CancellationToken cancellationToken)
    {
        IHeaderDictionary headers = new HeaderDictionary
        {
            ["Host"] = "localhost",
            ["Accept"] = "application/json",
        };
        var requestFeature = new HttpRequestFeature
        {
            Method = request.Method,
            Scheme = "http",
            Protocol = "HTTP/1.1",
            PathBase = string.Empty,
            Path = request.Path.Value!,
            QueryString = request.QueryString.Value ?? string.Empty,
            Headers = headers,
            Body = request.Body is { } body ? new MemoryStream(body) : Stream.Null,
        };
        if (request.Body is { } content)
        {
            headers.ContentType = "application/json";
            headers.ContentLength = content.Length;
        }

        await using var responseBody = new MemoryStream();
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpResponseFeature>(new HttpResponseFeature());
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(responseBody));
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = cancellationToken });

        var factory = applicationServices.GetRequiredService<IHttpContextFactory>();
        var context = factory.Create(features);
        try
        {
            if (options.ConfigureRequest is { } configure)
            {
                await configure(context, request.Context).ConfigureAwait(false);
            }

            await pipeline.Value(context).ConfigureAwait(false);
            await context.Response.CompleteAsync().ConfigureAwait(false);
            return await ReadResponseAsync(context.Response, responseBody, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            factory.Dispose(context);
        }
    }
}

/// <summary>A request prepared from operation inputs.</summary>
internal sealed record ApiEndpointRequest(
    string Method,
    PathString Path,
    QueryString QueryString,
    IReadOnlyDictionary<string, string> RouteValues,
    byte[]? Body,
    OperationInvocationContext? Context);

internal sealed partial class ApiEndpointInvocation(ApiEndpointTarget target, string method, string pathTemplate, string displayName)
{
    private IReadOnlyList<InvocationInput> _inputs = [];

    /// <summary>Creates a wrapper delegate that can be called from dynamically generated code to invoke this endpoint.</summary>
    internal Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>> CreateInvocationWrapper()
    {
        return async (inputs, context, ct) => await InvokeAsync(inputs, context, ct);
    }

    /// <summary>Creates a delegate for this endpoint that accepts JsonElement parameters and returns AspNetCoreEndpointResponse.</summary>
    internal Delegate CreateDelegate(IList<ApiParameterDescription> parameters)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new PlatformNotSupportedException(
                $"Cannot create delegate for endpoint '{displayName}': dynamic code generation is not supported in this runtime environment (e.g., Native AOT, constrained hosts). " +
                "Ensure the application runs in an environment that supports System.Reflection.Emit.");
        }

        var inputs = parameters
            .Where(static parameter => !string.IsNullOrWhiteSpace(parameter.Name))
            .Select(static parameter => InvocationInput.Create(parameter))
            .Where(static input => input is not null)
            .Cast<InvocationInput>()
            .ToArray();

        if (inputs.Count(static input => input.Source == InvocationInputSource.Body) > 1)
        {
            throw new InvalidOperationException($"Endpoint '{displayName}' has more than one request body parameter.");
        }

        var parameterNames = inputs.Select(static input => input.Name).ToArray();
        if (parameterNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parameterNames.Length)
        {
            throw new InvalidOperationException($"Endpoint '{displayName}' has duplicate API parameter names.");
        }

        _inputs = inputs;
        var parameterTypes = inputs
            .Select(static _ => typeof(JsonElement?))
            .Append(typeof(OperationInvocationContext))
            .Append(typeof(CancellationToken))
            .ToArray();
        var returnType = typeof(Task<AspNetCoreEndpointResponse>);
        var delegateType = Expression.GetDelegateType([.. parameterTypes, returnType]);

        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"DotNetAgentSurface.AspNetCore.Invocation.{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("Invocation");
        var typeBuilder = module.DefineType(
            "EndpointInvocation",
            TypeAttributes.Public | TypeAttributes.Sealed);
        var wrapperDelegateField = typeBuilder.DefineField(
            "_wrapperDelegate",
            typeof(Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>>),
            FieldAttributes.Private | FieldAttributes.InitOnly);
        var constructor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [typeof(Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>>)]);
        var constructorIl = constructor.GetILGenerator();
        constructorIl.Emit(OpCodes.Ldarg_0);
        constructorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        constructorIl.Emit(OpCodes.Ldarg_0);
        constructorIl.Emit(OpCodes.Ldarg_1);
        constructorIl.Emit(OpCodes.Stfld, wrapperDelegateField);
        constructorIl.Emit(OpCodes.Ret);

        var methodBuilder = typeBuilder.DefineMethod(
            "InvokeAsync",
            MethodAttributes.Public,
            returnType,
            parameterTypes);
        for (var index = 0; index < parameterNames.Length; index++)
        {
            methodBuilder.DefineParameter(index + 1, ParameterAttributes.None, parameterNames[index]);
        }

        methodBuilder.DefineParameter(parameterTypes.Length - 1, ParameterAttributes.Optional | ParameterAttributes.HasDefault, "invocationContext").SetConstant(null);
        methodBuilder.DefineParameter(parameterTypes.Length, ParameterAttributes.None, "cancellationToken");
        var il = methodBuilder.GetILGenerator();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, wrapperDelegateField);

        il.Emit(OpCodes.Ldc_I4, inputs.Length);
        il.Emit(OpCodes.Newarr, typeof(object));
        for (var index = 0; index < inputs.Length; index++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldarg, index + 1);
            il.Emit(OpCodes.Box, typeof(JsonElement?));
            il.Emit(OpCodes.Stelem_Ref);
        }

        il.Emit(OpCodes.Ldarg, parameterTypes.Length - 1);
        il.Emit(OpCodes.Ldarg, parameterTypes.Length);
        il.Emit(OpCodes.Callvirt, typeof(Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>>).GetMethod("Invoke")!);
        il.Emit(OpCodes.Ret);

        var wrapperType = typeBuilder.CreateType()!;
        var invocationWrapper = CreateInvocationWrapper();
        var wrapper = Activator.CreateInstance(wrapperType, invocationWrapper)!;
        return Delegate.CreateDelegate(delegateType, wrapper, wrapperType.GetMethod("InvokeAsync")!);
    }

    private Task<AspNetCoreEndpointResponse> InvokeAsync(object?[] inputs, OperationInvocationContext? context, CancellationToken cancellationToken)
        => target.SendAsync(CreateRequest(inputs, context), cancellationToken);

    private ApiEndpointRequest CreateRequest(object?[] inputs, OperationInvocationContext? context)
    {
        var routeValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var query = new QueryBuilder();
        byte[]? body = null;
        for (var index = 0; index < _inputs.Count; index++)
        {
            var value = (JsonElement?)inputs[index];
            if (!HasValue(value))
            {
                continue;
            }

            var input = _inputs[index];
            switch (input.Source)
            {
                case InvocationInputSource.Path:
                    routeValues[input.Name] = ToRequestValue(value!.Value);
                    break;
                case InvocationInputSource.Query:
                    foreach (var requestValue in ToRequestValues(value!.Value))
                    {
                        query.Add(input.Name, requestValue);
                    }

                    break;
                case InvocationInputSource.Body:
                    body = Encoding.UTF8.GetBytes(value!.Value.GetRawText());
                    break;
            }
        }

        return new ApiEndpointRequest(method, BuildPath(pathTemplate, routeValues), query.ToQueryString(), routeValues, body, context);
    }

    /// <summary>
    /// Substitutes route values into a route template such as <c>items/{id:guid}/{slug?}</c>. Constraints, defaults and
    /// optional markers are dropped; a missing optional value removes its segment; catch-all values keep their slashes.
    /// </summary>
    internal static PathString BuildPath(string template, IReadOnlyDictionary<string, string> routeValues)
    {
        var segments = new List<string>();
        foreach (var segment in template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var missing = false;
            var resolved = RouteParameter().Replace(segment, match =>
            {
                var catchAll = match.Groups["catchAll"].Success;
                if (!routeValues.TryGetValue(match.Groups["name"].Value, out var value))
                {
                    missing = true;
                    return string.Empty;
                }

                return catchAll
                    ? string.Join('/', value.Split('/').Select(Uri.EscapeDataString))
                    : Uri.EscapeDataString(value);
            });

            if (missing && string.IsNullOrEmpty(resolved))
            {
                continue;
            }

            segments.Add(resolved);
        }

        return new PathString("/" + string.Join('/', segments));
    }

    [GeneratedRegex(@"\{(?<catchAll>\*{1,2})?(?<name>[^{}:=?*]+)[^{}]*\}")]
    private static partial Regex RouteParameter();

    private static bool HasValue(JsonElement? value) => value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };

    private static string ToRequestValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.True => bool.TrueString.ToLowerInvariant(),
        JsonValueKind.False => bool.FalseString.ToLowerInvariant(),
        _ => value.GetRawText()
    };

    private static IEnumerable<string> ToRequestValues(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray().Select(ToRequestValue).ToArray();
        }

        return [ToRequestValue(value)];
    }

    private sealed record InvocationInput(string Name, InvocationInputSource Source)
    {
        public static InvocationInput? Create(ApiParameterDescription parameter)
        {
            if (parameter.Source == BindingSource.Path)
            {
                return new InvocationInput(parameter.Name, InvocationInputSource.Path);
            }

            if (parameter.Source == BindingSource.Query)
            {
                return new InvocationInput(parameter.Name, InvocationInputSource.Query);
            }

            return parameter.Source == BindingSource.Body
                ? new InvocationInput("body", InvocationInputSource.Body)
                : null;
        }
    }

    private enum InvocationInputSource
    {
        Path,
        Query,
        Body
    }
}
