using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hosting;
using DotNetAgentSurface.Samples.TaskTracker;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Samples.Commands;

internal static class CliAndMcpCommand
{
    // One executable, one dependency-injection composition, two surfaces:
    //   cli-and-mcp                       runs the MCP server over stdio
    //   cli-and-mcp cli <operation> ...   runs the plain command-line interface
    // Both surfaces share the registrations below; a CLI invocation never starts hosted services
    // and keeps stdout for the result only (logging goes to stderr).
    public static Task<int> RunAsync(string[] args) => AgentSurfaceApplication.RunAsync(args, app =>
    {
        app.ExecutableName = "das-samples cli-and-mcp";
        app.SkillDescription = "Manage the task tracker through its generated CLI operations.";

        app.ConfigureServices(builder =>
        {
            builder.Services.AddSingleton<TaskTrackerService>();
            builder.Services.AddSingleton<AuditLog>();
            builder.Services.AddSingleton<ReportOperations>();
        });

        app.ConfigureMcp(mcp => mcp.WithStdioServerTransport().WithAgentSurfaceCatalog());

        app.ConfigureCatalog(_ => OperationCatalog.Discover(
            XmlOperationDocumentationSource.ProbeAppBaseDirectory(),
            typeof(TaskTrackerService),
            typeof(ReportOperations)));

        app.AddGlobalOption("--audit-name", injectAs: "auditName", description: "Label recorded by operations that audit their work.");
        app.AddVerb("version", _ =>
        {
            Console.Out.WriteLine(typeof(CliAndMcpCommand).Assembly.GetName().Version);
            return 0;
        });
    });
}
