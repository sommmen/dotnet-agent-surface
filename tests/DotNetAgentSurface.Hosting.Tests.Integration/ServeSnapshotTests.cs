using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
public sealed class ServeSnapshotTests : IDisposable
{
    private static readonly OperationCatalog Catalog = OperationCatalog.Discover(typeof(Ops));
    private static readonly byte[] DllBytes = [1, 2, 3, 4];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "das-snap-" + Guid.NewGuid().ToString("N"));

    public ServeSnapshotTests()
    {
        Directory.CreateDirectory(Source);
    }

    private string Source => Path.Combine(_root, "source");

    private string Snapshot => Path.Combine(_root, "snapshot");

    private string SourceEntry => Path.Combine(Source, "app.dll");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Prepare_copies_the_tree_writes_the_manifest_last_and_returns_the_staged_entry()
    {
        SeedSource();
        File.WriteAllText(Path.Combine(Source, ".das-serve-snapshot.json"), "stale manifest from an earlier snapshot");
        var manifestExistedAfterCopy = true;

        var staged = await ServeSnapshot.PrepareAsync(SourceEntry, Snapshot, () => manifestExistedAfterCopy = File.Exists(ManifestPath), TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(Snapshot, "app.dll"), staged);
        Assert.False(manifestExistedAfterCopy);
        Assert.Equal(DllBytes, await File.ReadAllBytesAsync(staged, TestContext.Current.CancellationToken));
        Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(Snapshot, "app.deps.json"), TestContext.Current.CancellationToken));
        Assert.Equal("nested", await File.ReadAllTextAsync(Path.Combine(Snapshot, "sub", "deeper", "x.txt"), TestContext.Current.CancellationToken));
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(ManifestPath, TestContext.Current.CancellationToken));
        var root = manifest.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(Source, root.GetProperty("sourceRoot").GetString());
        Assert.Equal("app.dll", root.GetProperty("entry").GetString());
        var files = root.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("path").GetString()).ToArray();
        Assert.Equal(["app.deps.json", "app.dll", "sub/deeper/x.txt"], files);
        var dll = root.GetProperty("files").EnumerateArray().Single(file => file.GetProperty("path").GetString() == "app.dll");
        Assert.Equal(DllBytes.Length, dll.GetProperty("length").GetInt64());
        Assert.Equal(File.GetLastWriteTimeUtc(SourceEntry).Ticks, dll.GetProperty("lastWriteUtcTicks").GetInt64());
    }

    [Fact]
    public async Task Prepare_is_exposed_publicly_and_delegates_to_the_same_behaviour()
    {
        SeedSource();

        var staged = await AgentSurfaceCliHost.PrepareServeSnapshotAsync(SourceEntry, Snapshot, TestContext.Current.CancellationToken);

        Assert.True(Path.IsPathRooted(staged));
        Assert.True(File.Exists(staged));
        Assert.True(File.Exists(ManifestPath));
    }

    [Fact]
    public async Task Prepare_rejects_a_missing_source_entry()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => ServeSnapshot.PrepareAsync(SourceEntry, Snapshot, null, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Snapshot));
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("inside")]
    [InlineData("parent")]
    [InlineData("indirect")]
    [InlineData("nonempty")]
    public async Task Prepare_rejects_a_destination_that_overlaps_the_source_or_is_not_empty(string kind)
    {
        SeedSource();
        var destination = kind switch
        {
            "equal" => Source,
            "inside" => Path.Combine(Source, "snap"),
            "parent" => _root,
            "indirect" => Path.Combine(Source, "sub", "..", "snap2"),
            _ => Snapshot,
        };
        if (kind == "nonempty")
        {
            Directory.CreateDirectory(Snapshot);
            File.WriteAllText(Path.Combine(Snapshot, "keep.txt"), "keep");
        }

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => ServeSnapshot.PrepareAsync(SourceEntry, destination, null, TestContext.Current.CancellationToken));

        Assert.Contains(kind == "nonempty" ? "empty" : "outside the build output", exception.Message);
        Assert.Equal(["app.deps.json", "app.dll", "sub"], Directory.GetFileSystemEntries(Source).Select(Path.GetFileName).Order().ToArray());
        if (kind == "nonempty")
        {
            Assert.Equal("keep", File.ReadAllText(Path.Combine(Snapshot, "keep.txt")));
        }
    }

    [Fact]
    public async Task Prepare_accepts_an_existing_empty_destination()
    {
        SeedSource();
        Directory.CreateDirectory(Snapshot);

        await ServeSnapshot.PrepareAsync(SourceEntry, Snapshot, null, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(ManifestPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prepare_fails_and_removes_the_snapshot_when_the_source_changes_while_copying(bool destinationExisted)
    {
        SeedSource();
        if (destinationExisted)
        {
            Directory.CreateDirectory(Snapshot);
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ServeSnapshot.PrepareAsync(
            SourceEntry,
            Snapshot,
            () => File.AppendAllText(Path.Combine(Source, "app.deps.json"), "grown"),
            TestContext.Current.CancellationToken));

        Assert.Equal("The build output changed while it was being copied; run the build to completion and prepare again.", exception.Message);
        Assert.False(File.Exists(ManifestPath));
        Assert.Empty(Directory.Exists(Snapshot) ? Directory.GetFileSystemEntries(Snapshot) : []);
    }

    [Fact]
    public async Task Prepare_rejects_a_directory_link_in_the_source()
    {
        SeedSource();
        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "secret.txt"), "secret");
        CreateDirectoryLink(Path.Combine(Source, "link"), target);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ServeSnapshot.PrepareAsync(SourceEntry, Snapshot, null, TestContext.Current.CancellationToken));

        Assert.Contains("link", exception.Message);
        Assert.False(Directory.Exists(Snapshot));
    }

    [Fact]
    public async Task Prepare_works_while_source_files_are_open_or_loaded_and_the_snapshot_never_locks_the_source()
    {
        SeedSource();
        await using var sourceHandle = new FileStream(SourceEntry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        await ServeSnapshot.PrepareAsync(SourceEntry, Snapshot, null, TestContext.Current.CancellationToken);

        var snapshotHandles = Directory.GetFiles(Snapshot, "*", SearchOption.AllDirectories)
            .Select(path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            .ToList();
        try
        {
            File.Delete(Path.Combine(Source, "app.deps.json"));
            File.WriteAllText(Path.Combine(Source, "app.deps.json"), "rebuilt");
            File.WriteAllText(Path.Combine(Source, "sub", "deeper", "x.txt"), "rebuilt");
            Assert.All(snapshotHandles, handle => Assert.True(handle.CanRead));
            Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(Snapshot, "app.deps.json"), TestContext.Current.CancellationToken));
        }
        finally
        {
            snapshotHandles.ForEach(handle => handle.Dispose());
        }
    }

    [Fact]
    public async Task Prepare_copies_a_build_output_whose_assemblies_are_loaded_in_this_process()
    {
        var loadedEntry = typeof(ServeSnapshotTests).Assembly.Location;

        var staged = await ServeSnapshot.PrepareAsync(loadedEntry, Snapshot, null, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(Snapshot, Path.GetFileName(loadedEntry)), staged);
        Assert.True(File.Exists(Path.Combine(Snapshot, Path.GetFileName(typeof(ServeSnapshot).Assembly.Location))));
    }

    [Fact]
    public async Task Check_is_fresh_when_nothing_changed_including_an_identical_rewrite()
    {
        var snapshot = await PrepareSeededAsync();
        var stamp = File.GetLastWriteTimeUtc(SourceEntry);

        Assert.Equal(ServeSnapshotState.Fresh, snapshot.Check().State);

        File.WriteAllBytes(SourceEntry, DllBytes);
        File.SetLastWriteTimeUtc(SourceEntry, stamp);

        Assert.Equal(ServeSnapshotState.Fresh, snapshot.Check().State);
    }

    [Fact]
    public async Task Check_is_stale_after_a_modified_file()
    {
        var snapshot = await PrepareSeededAsync();

        File.SetLastWriteTimeUtc(SourceEntry, File.GetLastWriteTimeUtc(SourceEntry).AddSeconds(2));

        var check = snapshot.Check();
        Assert.Equal(ServeSnapshotState.Stale, check.State);
        Assert.Contains("app.dll", check.Detail);
    }

    [Fact]
    public async Task Check_is_stale_after_a_resized_file()
    {
        var snapshot = await PrepareSeededAsync();

        File.AppendAllText(Path.Combine(Source, "sub", "deeper", "x.txt"), "more");

        Assert.Equal(ServeSnapshotState.Stale, snapshot.Check().State);
    }

    [Fact]
    public async Task Check_is_stale_after_a_new_file()
    {
        var snapshot = await PrepareSeededAsync();

        File.WriteAllText(Path.Combine(Source, "added.dll"), "new");

        var check = snapshot.Check();
        Assert.Equal(ServeSnapshotState.Stale, check.State);
        Assert.Contains("added.dll", check.Detail);
    }

    [Fact]
    public async Task Check_is_stale_after_a_deleted_file()
    {
        var snapshot = await PrepareSeededAsync();

        File.Delete(Path.Combine(Source, "app.deps.json"));

        Assert.Equal(ServeSnapshotState.Stale, snapshot.Check().State);
    }

    [Fact]
    public async Task Check_is_unavailable_when_the_source_directory_is_gone()
    {
        var snapshot = await PrepareSeededAsync();

        Directory.Delete(Source, recursive: true);

        var check = snapshot.Check();
        Assert.Equal(ServeSnapshotState.Unavailable, check.State);
        Assert.False(string.IsNullOrWhiteSpace(check.Detail));
    }

    [Fact]
    public async Task A_stale_check_latches_even_when_the_source_is_restored()
    {
        var snapshot = await PrepareSeededAsync();
        var stamp = File.GetLastWriteTimeUtc(SourceEntry);
        File.WriteAllBytes(SourceEntry, [9, 9]);
        Assert.Equal(ServeSnapshotState.Stale, snapshot.Check().State);

        File.WriteAllBytes(SourceEntry, DllBytes);
        File.SetLastWriteTimeUtc(SourceEntry, stamp);

        Assert.Equal(ServeSnapshotState.Stale, snapshot.Check().State);
    }

    [Fact]
    public async Task Gate_accepts_the_prepared_snapshot()
    {
        await PrepareSeededAsync();

        var gate = ServeSnapshot.Gate(Snapshot, "app.dll");

        Assert.True(gate.Ok);
        Assert.Null(gate.Message);
    }

    [Fact]
    public async Task Gate_accepts_a_base_directory_with_a_trailing_separator()
    {
        await PrepareSeededAsync();

        Assert.True(ServeSnapshot.Gate(Snapshot + Path.DirectorySeparatorChar, "app.dll").Ok);
    }

    [Fact]
    public void Gate_rejects_running_directly_from_the_build_output_without_a_manifest()
    {
        SeedSource();

        var gate = ServeSnapshot.Gate(Source, "app.dll");

        Assert.False(gate.Ok);
        Assert.StartsWith("Run serve from a prepared snapshot: call AgentSurfaceCliHost.PrepareServeSnapshotAsync, then start the staged assembly it returns.", gate.Message);
        Assert.Contains(".das-serve-snapshot.json", gate.Message);
    }

    [Fact]
    public async Task Gate_rejects_a_snapshot_whose_entry_is_not_the_running_assembly()
    {
        await PrepareSeededAsync();

        var gate = ServeSnapshot.Gate(Snapshot, "other.dll");

        Assert.False(gate.Ok);
        Assert.Contains("app.dll", gate.Message);
        Assert.Contains("other.dll", gate.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":2,"sourceRoot":"x","entry":"app.dll","files":[]}""")]
    [InlineData("""{"version":1,"entry":"app.dll","files":[]}""")]
    public async Task Gate_rejects_an_unreadable_or_unsupported_manifest(string manifest)
    {
        await PrepareSeededAsync();
        await File.WriteAllTextAsync(ManifestPath, manifest, TestContext.Current.CancellationToken);

        var gate = ServeSnapshot.Gate(Snapshot, "app.dll");

        Assert.False(gate.Ok);
        Assert.StartsWith("Run serve from a prepared snapshot", gate.Message);
    }

    [Fact]
    public async Task Gate_rejects_a_manifest_whose_source_root_is_the_base_directory_or_missing()
    {
        await PrepareSeededAsync();
        var manifest = await File.ReadAllTextAsync(ManifestPath, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(ManifestPath, manifest.Replace(JsonSerializer.Serialize(Source), JsonSerializer.Serialize(Snapshot)), TestContext.Current.CancellationToken);
        var same = ServeSnapshot.Gate(Snapshot, "app.dll");
        await File.WriteAllTextAsync(ManifestPath, manifest.Replace(JsonSerializer.Serialize(Source), JsonSerializer.Serialize(Path.Combine(_root, "gone"))), TestContext.Current.CancellationToken);
        var missing = ServeSnapshot.Gate(Snapshot, "app.dll");

        Assert.False(same.Ok);
        Assert.Contains("source", same.Message);
        Assert.False(missing.Ok);
        Assert.Contains("source", missing.Message);
    }

    [Fact]
    public async Task Serving_refuses_a_call_with_stale_build_after_the_source_changes_and_runs_nothing()
    {
        await PrepareSeededAsync();
        var counters = new Counters();

        var result = await ServeAsync(
            counters,
            Lines(
                """{"operation":"ping"}""",
                """{"operation":"touch-source"}""",
                """{"operation":"ping"}""",
                """not json""",
                """{"operation":"ping"}""",
                """{"command":"exit"}"""));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(6, result.Responses.Count);
        Assert.Equal("pong", result.Responses[0].GetProperty("output").GetString()?.Trim());
        Assert.Equal(0, result.Responses[1].GetProperty("exitCode").GetInt32());
        const string staleLine = """{"exitCode":1,"code":"stale_build","error":"Build output changed. Prepare a new snapshot and restart this serve session."}""";
        Assert.Equal(staleLine, result.Responses[2].GetRawText());
        Assert.Equal("usage", result.Responses[3].GetProperty("code").GetString());
        Assert.Equal(staleLine, result.Responses[4].GetRawText());
        Assert.Equal("""{"exitCode":0,"output":"bye"}""", result.Responses[5].GetRawText());
        Assert.Equal(2, counters.Scopes);
        Assert.Equal(2, counters.Calls);
    }

    [Fact]
    public async Task Serving_reports_an_unreadable_source_with_the_same_code()
    {
        await PrepareSeededAsync();
        var counters = new Counters();

        var result = await ServeAsync(counters, Lines("""{"operation":"remove-source"}""", """{"operation":"ping"}"""));

        Assert.Equal("stale_build", result.Responses[1].GetProperty("code").GetString());
        Assert.StartsWith("Build output is not readable: ", result.Responses[1].GetProperty("error").GetString());
        Assert.EndsWith(". Prepare a new snapshot and restart this serve session.", result.Responses[1].GetProperty("error").GetString());
        Assert.Equal(1, counters.Calls);
    }

    [Fact]
    public async Task Serving_from_an_unprepared_directory_exits_two_with_the_stage_then_execute_instruction()
    {
        SeedSource();

        var result = await ServeAsync(new Counters(), Lines("""{"command":"exit"}"""), snapshotDirectory: Source);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("PrepareServeSnapshotAsync", result.Error);
        Assert.Empty(result.RawOutput);
    }

    [Fact]
    public async Task Serving_does_not_check_when_a_snapshot_is_not_required()
    {
        SeedSource();
        var counters = new Counters();
        var output = new StringWriter();

        var exitCode = await AgentSurfaceCliHost.ServeAsync(
            [],
            Catalog,
            () => Provider(counters),
            options => { options.Error = new StringWriter(); options.HandleCancelKeyPress = false; },
            new AgentSurfaceCliServeOptions { Input = Lines("""{"operation":"ping"}"""), Output = output, RequireSnapshot = false },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Contains("pong", output.ToString());
    }

    private string ManifestPath => Path.Combine(Snapshot, ".das-serve-snapshot.json");

    private void SeedSource()
    {
        Directory.CreateDirectory(Path.Combine(Source, "sub", "deeper"));
        File.WriteAllBytes(SourceEntry, DllBytes);
        File.WriteAllText(Path.Combine(Source, "app.deps.json"), "{}");
        File.WriteAllText(Path.Combine(Source, "sub", "deeper", "x.txt"), "nested");
    }

    private async Task<ServeSnapshot> PrepareSeededAsync()
    {
        SeedSource();
        await ServeSnapshot.PrepareAsync(SourceEntry, Snapshot, null, TestContext.Current.CancellationToken);
        var gate = ServeSnapshot.Gate(Snapshot, "app.dll");
        Assert.True(gate.Ok, gate.Message);
        return gate.Snapshot!;
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
    private static LineReader Lines(params string[] lines) => new(lines);

    private async Task<ServeResult> ServeAsync(Counters counters, LineReader input, string? snapshotDirectory = null)
    {
        counters.SourceEntry = SourceEntry;
        counters.Source = Source;
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await AgentSurfaceCliHost.ServeAsync(
            [],
            Catalog,
            () => Provider(counters),
            options => { options.Error = error; options.HandleCancelKeyPress = false; },
            new AgentSurfaceCliServeOptions
            {
                Input = input,
                Output = output,
                SnapshotDirectoryOverride = snapshotDirectory ?? Snapshot,
                EntryFileNameOverride = "app.dll",
            },
            TestContext.Current.CancellationToken);
        var lines = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
        return new ServeResult(exitCode, lines, output.ToString(), error.ToString());
    }

    private static IServiceProvider Provider(Counters counters) =>
        new ServiceCollection()
            .AddSingleton(counters)
            .AddScoped<Ops>()
            .AddScoped(provider => { provider.GetRequiredService<Counters>().Scopes++; return new ScopeMarker(); })
            .BuildServiceProvider();

    private sealed record ServeResult(int ExitCode, List<JsonElement> Responses, string RawOutput, string Error);

    private sealed class LineReader(string[] lines) : StringReader(string.Join('\n', lines) + "\n");

    private sealed class ScopeMarker;

    private sealed class Counters
    {
        public int Scopes { get; set; }

        public int Calls { get; set; }

        public string SourceEntry { get; set; } = string.Empty;

        public string Source { get; set; } = string.Empty;
    }

    private sealed class Ops(Counters counters, ScopeMarker marker)
    {
        [AgentOperation("ping", "Pings")]
        public string Ping()
        {
            _ = marker;
            counters.Calls++;
            return "pong";
        }

        [AgentOperation("touch-source", "Changes the build output")]
        public string TouchSource()
        {
            counters.Calls++;
            File.AppendAllText(counters.SourceEntry, "rebuilt");
            return "touched";
        }

        [AgentOperation("remove-source", "Removes the build output")]
        public string RemoveSource()
        {
            counters.Calls++;
            Directory.Delete(counters.Source, recursive: true);
            return "removed";
        }
    }
}
