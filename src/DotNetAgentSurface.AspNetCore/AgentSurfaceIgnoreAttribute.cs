namespace DotNetAgentSurface.AspNetCore;

/// <summary>
/// Excludes an API Explorer endpoint from the catalog built by <c>AddFromApiExplorer</c>.
/// </summary>
/// <remarks>
/// Apply it to a controller or an action, or add it to a minimal API endpoint with
/// <c>.WithMetadata(new AgentSurfaceIgnoreAttribute())</c>. A marked endpoint is never cataloged, whatever
/// <see cref="AspNetCoreApiExplorerOptions.Include"/> returns. Use <c>Include</c> for rules that span many endpoints
/// and this attribute for a per-endpoint opt-out.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class AgentSurfaceIgnoreAttribute : Attribute
{
}

internal static class AgentSurfaceIgnore
{
    public static bool IsIgnored(IEnumerable<object> metadata) => metadata.OfType<AgentSurfaceIgnoreAttribute>().Any();
}
