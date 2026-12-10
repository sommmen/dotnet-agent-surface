using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.SignalR;
using Microsoft.AspNetCore.SignalR;

namespace DotNetAgentSurface.Samples.Commands;

internal static class SignalRCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var urls = WebHostOptions.Split(args, out var extra);
        if (extra.Length > 0)
        {
            throw new UsageException($"Unexpected options: {string.Join(' ', extra)}");
        }

        if (urls is not null && !AllLoopback(urls))
        {
            throw new UsageException("The signalr sample auto-approves dangerous operations and has no authentication, so --urls must be loopback addresses only (localhost, 127.0.0.1 or [::1]).");
        }

        var builder = WebApplication.CreateBuilder();
        WebHostOptions.Apply(builder, urls);
        builder.Services.AddSignalR();

        var app = builder.Build();
        var catalog = new OperationCatalogBuilder()
            .AddSignalRSendOperations(app.Services.GetRequiredService<IHubContext<NotificationsHub>>())
            .Build();
        var invoker = new OperationInvoker(
            app.Services,
            policies: [new DangerousOperationConfirmationPolicy((_, _, _) => ValueTask.FromResult(true))]);

        app.MapGet("/", () => Results.Ok(new
        {
            name = "DotNet Agent Surface SignalR sample",
            hub = "/notifications",
            operations = catalog.Operations.Select(operation => operation.Name)
        }));
        app.MapHub<NotificationsHub>("/notifications");

        app.MapGet("/operations", () => Results.Ok(catalog.Operations.Select(operation => new
        {
            operation.Name,
            operation.Description,
            operation.Category,
            safetyLevel = operation.SafetyLevel.ToString(),
            parameters = operation.Parameters.Select(parameter => parameter.Name)
        })));

        app.MapPost("/operations/{name}", async (string name, JsonElement? inputs, CancellationToken cancellationToken) =>
        {
            var operation = catalog.Operations.SingleOrDefault(operation => string.Equals(operation.Name, name, StringComparison.OrdinalIgnoreCase));
            if (operation is null)
            {
                return Results.NotFound();
            }

            var result = await invoker.InvokeAsync(operation, ToInputs(inputs), cancellationToken);
            return result.Succeeded ? Results.Ok(result.Value) : Results.BadRequest(result.Error);
        });

        await app.RunAsync();
        return 0;
    }

    static bool AllLoopback(string urls) => urls
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .All(url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)));

    static IReadOnlyDictionary<string, JsonElement>? ToInputs(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } objectValue)
        {
            return null;
        }

        return objectValue.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.OrdinalIgnoreCase);
    }
}

internal sealed class NotificationsHub : Hub;
