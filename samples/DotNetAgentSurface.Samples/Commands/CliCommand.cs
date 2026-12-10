using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hosting;
using DotNetAgentSurface.Samples.TaskTracker;

namespace DotNetAgentSurface.Samples.Commands;

internal static class CliCommand
{
    public static Task<int> RunAsync(string[] args)
    {
        var catalog = OperationCatalog.Discover(
            XmlOperationDocumentationSource.ProbeAppBaseDirectory(),
            typeof(TaskTrackerService));
        return AgentSurfaceCliHost.RunAsync(args, catalog, () => new SingleServiceProvider(new TaskTrackerService()), options =>
        {
            options.ExecutableName = "das-samples cli";
            options.SkillName = "tasktracker-cli";
            options.SkillDescription = "Manage the task tracker through its generated CLI operations.";
            options.DisposeServices = false;
        });
    }

    /// <summary>Resolves a single pre-built service instance, sufficient for a single-service sample host.</summary>
    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}
