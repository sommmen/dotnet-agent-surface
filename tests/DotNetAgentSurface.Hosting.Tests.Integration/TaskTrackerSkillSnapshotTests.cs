using System.Diagnostics;
using System.Reflection;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

public sealed class TaskTrackerSkillSnapshotTests
{
    [Fact]
    public async Task Committed_skill_snapshot_matches_descriptions_resolved_from_xml_documentation()
    {
        var cliPath = Metadata("SampleHostPath");
        var snapshotPath = Metadata("TaskTrackerSkillSnapshotPath");
        Assert.True(File.Exists(cliPath), $"The samples dispatcher was not built at '{cliPath}'.");

        var output = Path.Combine(Path.GetTempPath(), $"agent-surface-snapshot-{Guid.NewGuid():N}");
        try
        {
            using var process = Process.Start(new ProcessStartInfo("dotnet")
            {
                ArgumentList = { cliPath, "cli", "generate", "--output", output },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            try
            {
                await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                    await Task.WhenAll(stdout, stderr).ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }
            Assert.True(process.ExitCode == 0, await stdout + await stderr);

            var expected = RelativeFiles(snapshotPath);
            Assert.Equal(expected, RelativeFiles(output));
            foreach (var relativePath in expected)
            {
                var committed = await File.ReadAllTextAsync(Path.Combine(snapshotPath, relativePath), TestContext.Current.CancellationToken);
                var generated = await File.ReadAllTextAsync(Path.Combine(output, relativePath), TestContext.Current.CancellationToken);
                if (relativePath.EndsWith(".json", StringComparison.Ordinal))
                {
                    // Schema shape varies with the resolved schema-library version; only the descriptions come from XML comments.
                    Assert.Equal(Descriptions(committed), Descriptions(generated));
                }
                else
                {
                    Assert.Equal(Normalize(committed), Normalize(generated));
                }
            }
            var commands = await File.ReadAllTextAsync(Path.Combine(output, "references", "commands.md"), TestContext.Current.CancellationToken);
            Assert.Contains("Creates an incomplete task with a required title and optional notes.", commands);
            Assert.Contains("The task title.", commands);
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }
    }

    private static string Metadata(string key) => typeof(TaskTrackerSkillSnapshotTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == key).Value!;

    private static string[] RelativeFiles(string root) => Directory
        .GetFiles(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static string[] Descriptions(string json)
    {
        var found = new List<string>();
        using var document = System.Text.Json.JsonDocument.Parse(json);
        Collect(document.RootElement, string.Empty, found);
        return [.. found];
    }

    private static void Collect(System.Text.Json.JsonElement element, string path, List<string> found)
    {
        if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "description" && property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    found.Add(path + "=" + property.Value.GetString());
                }
                else
                {
                    Collect(property.Value, path + "/" + property.Name, found);
                }
            }
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");
}