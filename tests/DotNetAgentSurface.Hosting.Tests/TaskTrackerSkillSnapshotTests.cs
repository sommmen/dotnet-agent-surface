using System.Diagnostics;
using System.Reflection;

namespace DotNetAgentSurface.Hosting.Tests;

public sealed class TaskTrackerSkillSnapshotTests
{
    [Fact]
    public async Task Committed_skill_snapshot_matches_descriptions_resolved_from_xml_documentation()
    {
        var cliPath = Metadata("TaskTrackerCliPath");
        var snapshotPath = Metadata("TaskTrackerSkillSnapshotPath");
        Assert.True(File.Exists(cliPath), $"Sample host was not built at '{cliPath}'.");

        var output = Path.Combine(Path.GetTempPath(), $"agent-surface-snapshot-{Guid.NewGuid():N}");
        try
        {
            using var process = Process.Start(new ProcessStartInfo("dotnet")
            {
                ArgumentList = { cliPath, "generate", "--output", output },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0, await stdout + await stderr);

            var expected = RelativeFiles(snapshotPath);
            Assert.Equal(expected, RelativeFiles(output));
            foreach (var relativePath in expected)
            {
                Assert.Equal(
                    Normalize(await File.ReadAllTextAsync(Path.Combine(snapshotPath, relativePath), TestContext.Current.CancellationToken)),
                    Normalize(await File.ReadAllTextAsync(Path.Combine(output, relativePath), TestContext.Current.CancellationToken)));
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

    private static string Normalize(string text) => text.Replace("\r\n", "\n");
}