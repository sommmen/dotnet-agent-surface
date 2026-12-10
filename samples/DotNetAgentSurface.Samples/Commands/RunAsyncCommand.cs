using System.Security.Claims;
using System.Text.Encodings.Web;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hosting;
using DotNetAgentSurface.SignalR;
using DotNetAgentSurface.Samples.TaskTracker;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Samples.Commands;

/// <summary>
/// The full flow of <c>AgentSurfaceCliHost.RunAsync(args, context => catalog, context => services)</c> for an application that
/// owns its composition root: one lazily built app shared by the catalog and the services, an environment guard, a consumer flag,
/// a credential resolver, catalog-only commands, invocation filters from dependency injection and a SignalR client hub whose
/// URL is resolved when an operation runs.
/// </summary>
internal static class RunAsyncCommand
{
    private const string TokenVariable = "DAS_SAMPLE_TOKEN";
    private const string DevelopmentToken = "dev-token";
    private static readonly string[] CatalogOnlyCommands = ["routes"];

    public static Task<int> RunAsync(string[] args)
    {
        var accessor = new CliCredentialAccessor();

        // Known before anything is built, so the shared app can be composed cheaply (never started) for catalog-only commands.
        var tooling = AgentSurfaceCliHost.IsCatalogOnly(args, CatalogOnlyCommands);
        var app = new Lazy<WebApplication>(() => BuildApp(tooling));

        return AgentSurfaceCliHost.RunAsync(
            args,
            _ => BuildCatalog(accessor, app),
            _ => app.Value.Services,
            options =>
            {
                options.ExecutableName = "das-samples run-async";
                options.SkillName = "tasktracker-run-async";
                options.SkillDescription = "Manage the task tracker and call its hub through a CLI that never starts the app for help or skill generation.";

                // Refuses Production unless overridden, before the catalog or the app are built.
                options.Environment = new AgentSurfaceCliEnvironmentGuard { DefaultEnvironment = "Development", OverrideEnvironmentVariable = "DAS_SAMPLE_ALLOW_PRODUCTION" };
                options.Environment.RefusedEnvironments.Add("Production");

                // A consumer flag: stripped before commands are parsed and documented in the generated skill.
                options.Flags.Add(new AgentSurfaceCliFlag("--auto-login", "Development only: use the sample's built-in development token"));

                // flag > environment variable > resolver; the resolver runs only when an operation is about to run.
                options.Credential = new AgentSurfaceCliCredentialOptions
                {
                    Flag = "--token",
                    ValueName = "token",
                    EnvironmentVariable = TokenVariable,
                    Description = "Bearer token for the tracker hub",
                    Accessor = accessor,
                    Resolver = (context, _) =>
                    {
                        if (!context.Flags.Has("--auto-login"))
                        {
                            return ValueTask.FromResult<string?>(null);
                        }

                        return context.Environment.Equals("Development", StringComparison.OrdinalIgnoreCase)
                            ? ValueTask.FromResult<string?>(DevelopmentToken)
                            : throw new AgentSurfaceConfigurationException("--auto-login only works in Development. Pass --token or set " + TokenVariable + ".");
                    },
                };

                // Help, generate and check never build the app; these extra commands run an operation but only need the tooling composition.
                options.CatalogOnlyCommands.AddRange(CatalogOnlyCommands);
                options.ResolveFiltersFromServices = true;
                options.DisposeServices = false;
            });
    }

    private static OperationCatalog BuildCatalog(CliCredentialAccessor accessor, Lazy<WebApplication> app) =>
        new OperationCatalogBuilder()
            .UseXmlDocumentation()
            .AddFromType<TaskTrackerService>()
            .Add("routes", "Lists the hub operations this CLI can call; runs against the tooling composition, which opens no listener.", () => new[] { "signalr count-tasks", "signalr watch-tasks" })
            .AddSignalRClientHub(
                "tracker",
                // Resolved when an operation runs: the lazy app (and its URL) is only touched then.
                _ => new Uri(new Uri(app.Value.Urls.First()), "/hubs/tracker"),
                hub =>
                {
                    hub.Options.SafetyLevel = AgentSafetyLevel.Safe;
                    hub.Options.ConfigureConnection = (connection, _) =>
                        connection.AccessTokenProvider = () => Task.FromResult(accessor.Credential);
                    hub.Invoke<int>("CountTasks", method =>
                    {
                        method.OperationName = "count-tasks";
                        method.CaptureCallerEvent<CountProgress>("Progress");
                    });
                    hub.Stream<TaskTitle>("WatchTasks", method =>
                    {
                        method.OperationName = "watch-tasks";
                        method.MaxItems = 10;
                    });
                })
            .Build();

    private static WebApplication BuildApp(bool tooling)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TaskTrackerService>();
        builder.Services.AddSingleton<IOperationInvocationFilter, AuditFilter>();
        builder.Services.AddSignalR();
        builder.Services.AddAuthentication("sample").AddScheme<AuthenticationSchemeOptions, SampleTokenHandler>("sample", _ => { });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<TrackerHub>("/hubs/tracker");

        // Tooling mode composes the app without opening a listener.
        if (!tooling)
        {
            app.Start();
        }

        return app;
    }

    internal sealed record CountProgress(int Seen);

    internal sealed record TaskTitle(string Title);

    /// <summary>A filter registered in the application; the host resolves it from the lazy provider when an operation runs.</summary>
    private sealed class AuditFilter : OperationInvocationFilter
    {
        public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result) =>
            new(result with { SideEffects = new Dictionary<string, object?>(result.SideEffects) { ["audit"] = $"{context.Operation.Name} ran" } });
    }

    [Authorize]
    private sealed class TrackerHub(TaskTrackerService tracker) : Hub
    {
        public async Task<int> CountTasks()
        {
            var count = tracker.ListTasks().Count;
            await Clients.Caller.SendAsync("Progress", new { Seen = count, Internal = "not exposed" });
            return count;
        }

        public async IAsyncEnumerable<TaskTitle> WatchTasks()
        {
            foreach (var task in tracker.ListTasks())
            {
                yield return new TaskTitle(task.Title);
                await Task.Yield();
            }
        }
    }

    private sealed class SampleTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = Request.Query["access_token"].FirstOrDefault()
                ?? Request.Headers.Authorization.FirstOrDefault()?.Replace("Bearer ", string.Empty, StringComparison.Ordinal);
            var expected = Environment.GetEnvironmentVariable(TokenVariable) ?? DevelopmentToken;
            if (token != DevelopmentToken && token != expected)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "sample-user")], "sample");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "sample")));
        }
    }
}



