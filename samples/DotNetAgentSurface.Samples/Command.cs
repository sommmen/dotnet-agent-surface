namespace DotNetAgentSurface.Samples;

internal sealed record Command(string Summary, string Usage, Func<string[], Task<int>> Run, string Details);

internal sealed class UsageException(string message) : Exception(message);
