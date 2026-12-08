using System.Collections;
using System.Globalization;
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
using Microsoft.AspNetCore.WebUtilities;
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

    protected static async Task<AspNetCoreEndpointResponse> ReadResponseAsync(HttpResponse response, MemoryStream body, AspNetCoreApiExplorerOptions options, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers)
        {
            headers[name] = string.Join(", ", values.ToArray());
        }

        if (IsText(response.ContentType, body.Length))
        {
            body.Position = 0;
            using var reader = new StreamReader(body, Encoding.UTF8, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            return new AspNetCoreEndpointResponse(response.StatusCode, response.ContentType, text) { Headers = headers };
        }

        var file = await WriteArtifactAsync(response, body, options, cancellationToken).ConfigureAwait(false);
        return new AspNetCoreEndpointResponse(response.StatusCode, response.ContentType, string.Empty)
        {
            Headers = headers,
            BodyFile = file,
            ContentLength = body.Length,
        };
    }

    private static readonly HashSet<string> TextSubtypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "xml", "javascript", "x-www-form-urlencoded", "yaml", "x-yaml", "csv", "html", "problem+json",
    };

    private static readonly string[] TextSubtypeSuffixes = ["+json", "+xml", "+yaml"];

    internal static bool IsText(string? contentType, long length)
    {
        if (length == 0 || string.IsNullOrWhiteSpace(contentType))
        {
            return true;
        }

        var mediaType = contentType.Split(';')[0].Trim();
        if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var slash = mediaType.IndexOf('/');
        var subtype = slash < 0 ? mediaType : mediaType[(slash + 1)..];
        return TextSubtypes.Contains(subtype)
            || TextSubtypeSuffixes.Any(suffix => subtype.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }
    private static async Task<string> WriteArtifactAsync(HttpResponse response, MemoryStream body, AspNetCoreApiExplorerOptions options, CancellationToken cancellationToken)
    {
        var directory = Path.GetFullPath(options.ArtifactDirectory ?? Path.Combine(Path.GetTempPath(), "dotnet-agent-surface", "artifacts"));
        Directory.CreateDirectory(directory);
        var prefix = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}";
        var name = ContentDispositionFileName(response) is { Length: > 0 } fileName
            ? $"{prefix}-{fileName}"
            : prefix + ExtensionFor(response.ContentType);
        var path = Path.Combine(directory, name);
        await File.WriteAllBytesAsync(path, body.ToArray(), cancellationToken).ConfigureAwait(false);
        return path;
    }

    private static string? ContentDispositionFileName(HttpResponse response)
    {
        if (!System.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(response.Headers.ContentDisposition.ToString(), out var disposition))
        {
            return null;
        }

        var raw = (disposition.FileNameStar ?? disposition.FileName)?.Trim('"');
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var name = Path.GetFileName(raw.Replace('\\', '/'));
        var cleaned = string.Concat(name.Select(static character => Array.IndexOf(Path.GetInvalidFileNameChars(), character) >= 0 ? '_' : character)).Trim('.', ' ');
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string ExtensionFor(string? contentType) => contentType?.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "application/pdf" => ".pdf",
        "application/zip" => ".zip",
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
        _ => ".bin",
    };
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
        return await ReadResponseAsync(context.Response, responseBody, options, cancellationToken).ConfigureAwait(false);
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
        var response = new InProcessResponseFeature(responseBody);
        // The scope is owned here because the default RequestServicesFeature only disposes it from Response.OnCompleted,
        // which a server would fire after the response.
        await using var scope = applicationServices.CreateAsyncScope();
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(response);
        features.Set<IServiceProvidersFeature>(new ServiceProvidersFeature { RequestServices = scope.ServiceProvider });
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
            return await ReadResponseAsync(context.Response, responseBody, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await response.FireOnCompletedAsync().ConfigureAwait(false);
            }
            finally
            {
                factory.Dispose(context);
            }
        }
    }
}

/// <summary>
/// Response and response-body feature for an in-process request: it runs <c>OnStarting</c> callbacks before the first body
/// write or at completion, and records <c>OnCompleted</c> callbacks for <see cref="FireOnCompletedAsync"/>, as a server does.
/// </summary>
internal sealed class InProcessResponseFeature : IHttpResponseFeature, IHttpResponseBodyFeature
{
    private readonly Stack<(Func<object, Task> Callback, object State)> _onStarting = new();
    private readonly Stack<(Func<object, Task> Callback, object State)> _onCompleted = new();
    private readonly StartingStream _stream;
    private Task? _starting;

    public InProcessResponseFeature(Stream body)
    {
        _stream = new StartingStream(body, this);
    }

    public int StatusCode { get; set; } = StatusCodes.Status200OK;

    public string? ReasonPhrase { get; set; }

    public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

    [Obsolete("Use IHttpResponseBodyFeature.Stream.")]
    public Stream Body
    {
        get => _stream;
        set => throw new NotSupportedException("Replace the response body through IHttpResponseBodyFeature.");
    }

    public bool HasStarted { get; private set; }

    public Stream Stream => _stream;

    public System.IO.Pipelines.PipeWriter Writer => field ??= System.IO.Pipelines.PipeWriter.Create(_stream, new System.IO.Pipelines.StreamPipeWriterOptions(leaveOpen: true));

    public void OnStarting(Func<object, Task> callback, object state)
    {
        if (HasStarted)
        {
            throw new InvalidOperationException("The response has already started.");
        }

        _onStarting.Push((callback, state));
    }

    public void OnCompleted(Func<object, Task> callback, object state) => _onCompleted.Push((callback, state));

    public void DisableBuffering()
    {
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => _starting ??= FireOnStartingAsync();

    public async Task CompleteAsync()
    {
        await StartAsync().ConfigureAwait(false);
        await Writer.FlushAsync().ConfigureAwait(false);
    }

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        await SendFileFallback.SendFileAsync(_stream, path, offset, count, cancellationToken).ConfigureAwait(false);
    }

    public async Task FireOnCompletedAsync()
    {
        List<Exception>? errors = null;
        while (_onCompleted.TryPop(out var entry))
        {
            try
            {
                await entry.Callback(entry.State).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException(errors);
        }
    }

    private async Task FireOnStartingAsync()
    {
        while (_onStarting.TryPop(out var entry))
        {
            await entry.Callback(entry.State).ConfigureAwait(false);
        }

        HasStarted = true;
    }

    private sealed class StartingStream(Stream inner, InProcessResponseFeature owner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            owner.StartAsync().GetAwaiter().GetResult();
            inner.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await owner.StartAsync(cancellationToken).ConfigureAwait(false);
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await owner.StartAsync(cancellationToken).ConfigureAwait(false);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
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

internal sealed partial class ApiEndpointInvocation(ApiEndpointTarget target, string method, string pathTemplate, string displayName, AspNetCoreApiExplorerOptions? shaping = null)
{
    private IReadOnlyList<InvocationInput> _inputs = [];

    /// <summary>Creates a wrapper delegate that can be called from dynamically generated code to invoke this endpoint.</summary>
    internal Func<object?[], OperationInvocationContext?, CancellationToken, Task<AspNetCoreEndpointResponse>> CreateInvocationWrapper()
    {
        return async (inputs, context, ct) => await InvokeAsync(inputs, context, ct);
    }

    /// <summary>Gets the declared model type of each JSON-valued input of the delegate made by <see cref="CreateDelegate"/>, keyed by parameter name.</summary>
    internal IReadOnlyDictionary<string, Type> SchemaTypes { get; private set; } = new Dictionary<string, Type>();

    /// <summary>Creates a delegate for this endpoint that accepts JsonElement parameters and returns AspNetCoreEndpointResponse.</summary>
    internal Delegate CreateDelegate(IList<ApiParameterDescription> parameters, bool typed = false)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new PlatformNotSupportedException(
                $"Cannot create delegate for endpoint '{displayName}': dynamic code generation is not supported in this runtime environment (e.g., Native AOT, constrained hosts). " +
                "Ensure the application runs in an environment that supports System.Reflection.Emit.");
        }

        var inputs = MergeRouteAndQueryInputs(parameters
            .Where(static parameter => !string.IsNullOrWhiteSpace(parameter.Name))
            .Select(parameter => InvocationInput.Create(parameter, typed))
            .Where(static input => input is not null)
            .Cast<InvocationInput>()
            .ToArray());

        if (inputs.Count(static input => input.Source == InvocationInputSource.Body) > 1)
        {
            throw new InvalidOperationException($"Endpoint '{displayName}' has more than one request body parameter.");
        }

        var parameterNames = inputs.Select(static input => input.ParameterName).ToArray();
        if (parameterNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parameterNames.Length)
        {
            throw new InvalidOperationException($"Endpoint '{displayName}' has duplicate API parameter names.");
        }

        _inputs = inputs;
        SchemaTypes = inputs
            .Where(static input => input.Type == typeof(JsonElement?) && input.SchemaType is not null)
            .ToDictionary(static input => input.ParameterName, static input => input.SchemaType!, StringComparer.Ordinal);
        var parameterTypes = inputs
            .Select(static input => input.Type)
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
        for (var index = 0; index < inputs.Length; index++)
        {
            var input = inputs[index];
            if (input.IsOptional)
            {
                methodBuilder.DefineParameter(index + 1, ParameterAttributes.Optional | ParameterAttributes.HasDefault, input.ParameterName)
                    .SetConstant(input.DefaultValue);
            }
            else
            {
                methodBuilder.DefineParameter(index + 1, ParameterAttributes.None, input.ParameterName);
            }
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
            if (inputs[index].Type.IsValueType)
            {
                il.Emit(OpCodes.Box, inputs[index].Type);
            }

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

    // ApiExplorer reports one input per binding site, so a route value that a [FromQuery] model also binds, or a query key
    // bound by both a model property and a parameter, appears more than once. Those collapse into one input: a route
    // input keeps routing and mirrors its value to the query string; query duplicates are sent once.
    private static InvocationInput[] MergeRouteAndQueryInputs(InvocationInput[] inputs)
    {
        var merged = new List<InvocationInput>();
        foreach (var group in inputs.GroupBy(static input => input.Source == InvocationInputSource.Body ? "\0body" : input.Key, StringComparer.OrdinalIgnoreCase))
        {
            var members = group.ToArray();
            if (members.Length == 1 || members[0].Source == InvocationInputSource.Body)
            {
                merged.AddRange(members);
                continue;
            }

            var route = members.FirstOrDefault(static input => input.Source == InvocationInputSource.Path);
            var queries = members.Where(static input => input.Source == InvocationInputSource.Query).ToArray();
            if (route is not null)
            {
                merged.Add(route with { MirrorToQuery = queries.Length > 0 });
                continue;
            }

            var preferred = queries.FirstOrDefault(static input => char.IsLower(input.ParameterName[0])) ?? queries[0];
            merged.Add(preferred with
            {
                Type = MergeTypes(queries.Select(static input => input.Type)),
                IsOptional = queries.All(static input => input.IsOptional),
                DefaultValue = null,
                SchemaType = queries.Select(static input => input.SchemaType).FirstOrDefault(static type => type is not null),
            });
        }

        return [.. merged];
    }

    // Prefer the most specific shape: identical types stay, a collection beats its element type, anything else is JSON.
    private static Type MergeTypes(IEnumerable<Type> types)
    {
        var distinct = types.Distinct().ToArray();
        if (distinct.Length == 1)
        {
            return distinct[0];
        }

        var arrays = distinct.Where(static type => type.IsArray).Distinct().ToArray();
        if (arrays.Length == 1)
        {
            var element = arrays[0].GetElementType()!;
            if (distinct.All(type => type == arrays[0] || (Nullable.GetUnderlyingType(type) ?? type) == element))
            {
                return arrays[0];
            }
        }

        return typeof(JsonElement?);
    }

    private async Task<AspNetCoreEndpointResponse> InvokeAsync(object?[] inputs, OperationInvocationContext? context, CancellationToken cancellationToken)
    {
        var response = await target.SendAsync(CreateRequest(inputs, context), cancellationToken).ConfigureAwait(false);
        response = response with { IncludeHeaders = context?.IncludeResponseHeaders == true };
        if (shaping is null)
        {
            return response;
        }

        response = response with { Json = TryParseJson(response) };
        if (shaping.FailOnErrorStatus && !response.IsSuccessStatusCode)
        {
            throw new OperationException(DescribeFailure(response, shaping));
        }

        return response;
    }

    private static JsonElement? TryParseJson(AspNetCoreEndpointResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.Body) || response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string DescribeFailure(AspNetCoreEndpointResponse response, AspNetCoreApiExplorerOptions options)
    {
        var lines = new List<string> { $"HTTP {response.StatusCode} {ReasonPhrases.GetReasonPhrase(response.StatusCode)}".TrimEnd() };
        if (response.BodyFile is not null)
        {
            lines.Add($"The {response.ContentType} body ({response.ContentLength} bytes) was saved to {response.BodyFile}");
        }
        else if (!string.IsNullOrWhiteSpace(response.Body))
        {
            lines.Add(response.Body.Trim());
        }

        if (options.DescribeFailure?.Invoke(response) is { Length: > 0 } hint)
        {
            lines.Add(hint);
        }

        return string.Join("\n", lines);
    }

    private ApiEndpointRequest CreateRequest(object?[] inputs, OperationInvocationContext? context)
    {
        var routeValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var query = new QueryBuilder();
        byte[]? body = null;
        for (var index = 0; index < _inputs.Count; index++)
        {
            var value = inputs[index];
            if (value is null || value is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            {
                continue;
            }

            var input = _inputs[index];
            switch (input.Source)
            {
                case InvocationInputSource.Path:
                    var routeValue = ToRequestValues(value, input.IsTyped).FirstOrDefault() ?? string.Empty;
                    routeValues[input.Key] = routeValue;
                    if (input.MirrorToQuery)
                    {
                        query.Add(input.Key, routeValue);
                    }

                    break;
                case InvocationInputSource.Query:
                    foreach (var requestValue in ToRequestValues(value, input.IsTyped))
                    {
                        query.Add(input.Key, requestValue);
                    }

                    break;
                case InvocationInputSource.Body:
                    body = Encoding.UTF8.GetBytes(((JsonElement)value).GetRawText());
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

                // PathString holds the decoded path, as servers set IHttpRequestFeature.Path; only a '/' inside one
                // segment stays encoded, matching how servers leave %2F undecoded.
                return catchAll ? value : value.Replace("/", "%2F", StringComparison.Ordinal);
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

    private static string ToRequestValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.True => bool.TrueString.ToLowerInvariant(),
        JsonValueKind.False => bool.FalseString.ToLowerInvariant(),
        _ => value.GetRawText()
    };

    // Typed inputs carry complex values (and lists of them) as one JSON value, which is how JSON-aware query binders read
    // them; untyped inputs keep exploding arrays into repeated keys.
    private static IEnumerable<string> ToRequestValues(object value, bool typed) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } array when !typed => array.EnumerateArray().Select(ToRequestValue).ToArray(),
        JsonElement element => [ToRequestValue(element)],
        string text => [text],
        IEnumerable items => items.Cast<object?>().Where(static item => item is not null).Select(static item => FormatScalar(item!)).ToArray(),
        _ => [FormatScalar(value)],
    };

    private static string FormatScalar(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        Enum => value.ToString()!,
        DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private sealed record InvocationInput(string ParameterName, string Key, InvocationInputSource Source, Type Type, bool IsOptional, object? DefaultValue, bool IsTyped)
    {
        public bool MirrorToQuery { get; init; }

        public Type? SchemaType { get; init; }

        public static InvocationInput? Create(ApiParameterDescription parameter, bool typed)
        {
            InvocationInputSource source;
            if (parameter.Source == BindingSource.Path)
            {
                source = InvocationInputSource.Path;
            }
            else if (parameter.Source == BindingSource.Query)
            {
                source = InvocationInputSource.Query;
            }
            else if (parameter.Source == BindingSource.Body)
            {
                return new InvocationInput("body", "body", InvocationInputSource.Body, typeof(JsonElement?), typed && !parameter.IsRequired, null, typed) { SchemaType = DeclaredModelType(parameter) };
            }
            else
            {
                return null;
            }

            if (!typed)
            {
                return new InvocationInput(parameter.Name, parameter.Name, source, typeof(JsonElement?), false, null, false) { SchemaType = DeclaredModelType(parameter) };
            }

            var required = parameter.IsRequired || source == InvocationInputSource.Path;
            var type = MapType(parameter.Type, required);
            var defaultValue = !required && parameter.DefaultValue is { } value && value is not DBNull && !value.GetType().IsEnum
                && (Nullable.GetUnderlyingType(type) ?? type) == value.GetType()
                ? value
                : null;
            return new InvocationInput(ToParameterName(parameter.Name), parameter.Name, source, type, !required, defaultValue, true) { SchemaType = type == typeof(JsonElement?) ? DeclaredModelType(parameter) : null };
        }

        private static Type? DeclaredModelType(ApiParameterDescription parameter) =>
            parameter.Type is { } declared && declared != typeof(object) && (Nullable.GetUnderlyingType(declared) ?? declared) != typeof(JsonElement) ? declared : null;

        private static Type MapType(Type? declared, bool required)
        {
            if (declared is null)
            {
                return typeof(string);
            }

            var underlying = Nullable.GetUnderlyingType(declared) ?? declared;
            if (IsScalar(underlying))
            {
                return underlying.IsValueType && !required ? typeof(Nullable<>).MakeGenericType(underlying) : underlying;
            }

            if (TryGetElementType(underlying, out var element) && IsScalar(Nullable.GetUnderlyingType(element) ?? element))
            {
                return (Nullable.GetUnderlyingType(element) ?? element).MakeArrayType();
            }

            return typeof(JsonElement?);
        }

        private static bool TryGetElementType(Type type, out Type element)
        {
            if (type.IsArray)
            {
                element = type.GetElementType()!;
                return true;
            }

            var enumerable = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? type
                : type.GetInterfaces().FirstOrDefault(static candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            element = enumerable?.GetGenericArguments()[0] ?? typeof(object);
            return enumerable is not null && type != typeof(string);
        }

        private static bool IsScalar(Type type) =>
            type.IsPrimitive
            || type.IsEnum
            || type == typeof(string)
            || type == typeof(decimal)
            || type == typeof(Guid)
            || type == typeof(DateTime)
            || type == typeof(DateTimeOffset)
            || type == typeof(TimeSpan)
            || type == typeof(DateOnly)
            || type == typeof(TimeOnly)
            || type == typeof(Uri);

        // Flattened model members such as "Address.Street" are not valid CLI or MCP input names.
        private static string ToParameterName(string name) => new(name.Select(static character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
    }

    private enum InvocationInputSource
    {
        Path,
        Query,
        Body
    }
}
