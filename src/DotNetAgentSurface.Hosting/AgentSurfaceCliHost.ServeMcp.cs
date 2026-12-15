using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DotNetAgentSurface.Hosting;

public static partial class AgentSurfaceCliHost
{
    /// <summary>The MCP request metadata key carrying the per-call credential, a string that is never an operation input.</summary>
    internal const string McpCredentialMetadataKey = "io.dotnetagentsurface/credential";

    private static async Task<int> ServeMcpAsync(
        OperationCatalog catalog,
        OperationInvoker invoker,
        ServeSession session,
        Stream input,
        Stream output,
        TextWriter error,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        var adapter = new McpOperationAdapter(catalog, invoker);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idle = new ServeIdleLifetime(idleTimeout, () => shutdown.Cancel());

        // Handlers only, no ToolCollection: SDK tool primitives are matched by exact name first and would bypass the guarded call.
        var options = new McpServerOptions
        {
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. adapter.GetTools()] }),
                CallToolHandler = async (request, token) =>
                {
                    idle.Enter();
                    try
                    {
                        return await CallMcpToolAsync(adapter, session, request, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        idle.Exit();
                    }
                },
            },
        };
        options.Filters.Message.IncomingFilters.Add(next => (context, token) =>
        {
            idle.Arm();
            return next(context, token);
        });

        var transport = new StreamServerTransport(input, output, "dotnet-agent-surface");
        var server = McpServer.Create(transport, options);
        try
        {
            idle.Arm();
            await server.RunAsync(shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }

        if (idle.IsIdle && !cancellationToken.IsCancellationRequested)
        {
            Write(error, $"Idle for {idleTimeout}; stopping.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return 0;
    }

    private static async ValueTask<CallToolResult> CallMcpToolAsync(
        McpOperationAdapter adapter,
        ServeSession session,
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var parameters = request.Params;
        var name = parameters?.Name ?? string.Empty;
        var arguments = parameters?.Arguments is null ? null : new Dictionary<string, JsonElement>(parameters.Arguments);
        var principal = request.JsonRpcRequest.Context?.User;
        try
        {
            var confirmation = McpOperationServer.GetConfirmation(parameters?.Meta);
            return await session.RunAsync(
                AgentSurface.Mcp,
                request.JsonRpcRequest.Id.ToString(),
                ReadMcpCredential(parameters?.Meta),
                (invocation, token) => adapter.InvokeAsync(name, arguments, token, confirmation, invocation with { Principal = principal }),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ServeStaleBuildException exception)
        {
            return McpError(exception.Message);
        }
        catch (AgentSurfaceConfigurationException exception)
        {
            return McpError(exception.Message);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return McpError(exception.Message);
        }
    }

    private static string? ReadMcpCredential(JsonObject? metadata) =>
        metadata?[McpCredentialMetadataKey] is JsonValue value && value.TryGetValue<string>(out var credential) ? credential : null;

    private static CallToolResult McpError(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
