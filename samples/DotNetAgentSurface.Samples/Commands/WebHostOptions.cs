namespace DotNetAgentSurface.Samples.Commands;

internal static class WebHostOptions
{
    /// <summary>Extracts <c>--urls &lt;url&gt;</c> and returns the remaining arguments in <paramref name="remaining"/>.</summary>
    public static string? Split(string[] args, out string[] remaining)
    {
        string? urls = null;
        var rest = new List<string>();
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] != "--urls")
            {
                rest.Add(args[index]);
                continue;
            }

            urls = index + 1 < args.Length ? args[++index] : throw new UsageException("The --urls option requires a value.");
        }

        remaining = [.. rest];
        return urls;
    }

    public static void Apply(WebApplicationBuilder builder, string? urls)
    {
        if (urls is not null)
        {
            builder.WebHost.UseUrls(urls);
        }
    }
}