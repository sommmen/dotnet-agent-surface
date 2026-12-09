using DotNetAgentSurface.Hosting;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Samples.TaskTracker;

var services = new SingleServiceProvider(new TaskTrackerService());
var catalog = OperationCatalog.Discover(
    XmlOperationDocumentationSource.ProbeAppBaseDirectory(),
    typeof(TaskTrackerService));
return await AgentSurfaceCliHost.RunAsync(args, catalog, () => services, options =>
{
    options.ExecutableName = "tasktracker-cli";
    options.SkillName = "tasktracker-cli";
    options.SkillDescription = "Manage the task tracker through its generated CLI operations.";
    options.DisposeServices = false;
});

/// <summary>Resolves a single pre-built service instance, sufficient for a single-service sample host.</summary>
internal sealed class SingleServiceProvider(object service) : IServiceProvider
{
    public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
}
