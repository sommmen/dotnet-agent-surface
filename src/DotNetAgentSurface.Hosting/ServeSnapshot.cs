using System.Text.Json;

namespace DotNetAgentSurface.Hosting;

internal enum ServeSnapshotState
{
    Fresh,
    Stale,
    Unavailable,
}

internal readonly record struct ServeSnapshotCheck(ServeSnapshotState State, string? Detail);

internal readonly record struct ServeSnapshotGate(bool Ok, string? Message, ServeSnapshot? Snapshot);

/// <summary>A prepared copy of a build output: stages the copy, gates a resident run on it and detects a rebuilt source.</summary>
internal sealed class ServeSnapshot
{
    internal const string ManifestFileName = ".das-serve-snapshot.json";

    private const int ManifestVersion = 1;
    private const string GatePrefix = "Run serve from a prepared snapshot: call AgentSurfaceCliHost.PrepareServeSnapshotAsync, then start the staged assembly it returns.";

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly IReadOnlyDictionary<string, FileStamp> _files;
    private ServeSnapshotCheck? _latched;

    private ServeSnapshot(string sourceRoot, IReadOnlyDictionary<string, FileStamp> files)
    {
        SourceRoot = sourceRoot;
        _files = files;
    }

    internal string SourceRoot { get; }

    internal static async Task<string> PrepareAsync(string sourceEntryAssemblyPath, string snapshotDirectory, Action? afterCopy, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceEntryAssemblyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotDirectory);

        var sourceEntry = Path.GetFullPath(sourceEntryAssemblyPath);
        if (!File.Exists(sourceEntry))
        {
            throw new FileNotFoundException($"The entry assembly '{sourceEntry}' does not exist; build the application before preparing a snapshot.", sourceEntry);
        }

        var sourceRoot = TrimSeparators(Path.GetDirectoryName(sourceEntry)!);
        var destination = TrimSeparators(Path.GetFullPath(snapshotDirectory));
        if (Overlaps(sourceRoot, destination))
        {
            throw new ArgumentException($"The snapshot directory '{destination}' must be outside the build output being rebuilt ('{sourceRoot}'), and must not contain it.", nameof(snapshotDirectory));
        }

        if (File.Exists(destination))
        {
            throw new ArgumentException($"The snapshot directory '{destination}' is a file.", nameof(snapshotDirectory));
        }

        var created = !Directory.Exists(destination);
        if (!created && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            throw new ArgumentException($"The snapshot directory '{destination}' must not exist or be empty.", nameof(snapshotDirectory));
        }

        Directory.CreateDirectory(destination);
        try
        {
            var before = Scan(sourceRoot);
            foreach (var relative in before.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var local = relative.Replace('/', Path.DirectorySeparatorChar);
                await CopyFileAsync(Path.Combine(sourceRoot, local), Path.Combine(destination, local), cancellationToken).ConfigureAwait(false);
            }

            afterCopy?.Invoke();
            var after = Scan(sourceRoot);
            if (!SameFiles(before, after))
            {
                throw new InvalidOperationException("The build output changed while it was being copied; run the build to completion and prepare again.");
            }

            var entry = Path.GetFileName(sourceEntry);
            await WriteManifestAsync(Path.Combine(destination, ManifestFileName), new ManifestContent(sourceRoot, entry, before), cancellationToken).ConfigureAwait(false);
            return Path.Combine(destination, entry);
        }
        catch
        {
            Discard(destination, created);
            throw;
        }
    }

    internal static ServeSnapshotGate Gate(string baseDirectory, string entryFileName)
    {
        var manifestPath = Path.Combine(baseDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return Refuse($"'{baseDirectory}' has no {ManifestFileName}.");
        }

        if (!TryLoad(manifestPath, out var snapshot, out var entry, out var reason))
        {
            return Refuse(reason!);
        }

        if (!string.Equals(entry, entryFileName, PathComparison))
        {
            return Refuse($"The snapshot was prepared for '{entry}', not for the running assembly '{entryFileName}'.");
        }

        if (!File.Exists(Path.Combine(baseDirectory, entry!)))
        {
            return Refuse($"The snapshot is missing its entry assembly '{entry}'.");
        }

        var baseRoot = TrimSeparators(Path.GetFullPath(baseDirectory));
        if (Overlaps(snapshot!.SourceRoot, baseRoot))
        {
            return Refuse($"The snapshot directory '{baseRoot}' overlaps the source build output '{snapshot.SourceRoot}'.");
        }

        if (!Directory.Exists(snapshot.SourceRoot))
        {
            return Refuse($"The source build output '{snapshot.SourceRoot}' no longer exists.");
        }

        return new ServeSnapshotGate(true, null, snapshot);

        static ServeSnapshotGate Refuse(string detail) => new(false, $"{GatePrefix} {detail}", null);
    }

    internal ServeSnapshotCheck Check()
    {
        if (_latched is { } latched)
        {
            return latched;
        }

        var result = Compare();
        if (result.State != ServeSnapshotState.Fresh)
        {
            _latched = result;
        }

        return result;
    }

    private ServeSnapshotCheck Compare()
    {
        try
        {
            if (!Directory.Exists(SourceRoot))
            {
                return new(ServeSnapshotState.Unavailable, $"'{SourceRoot}' does not exist");
            }

            var live = Scan(SourceRoot);
            foreach (var (path, stamp) in _files)
            {
                if (!live.TryGetValue(path, out var current))
                {
                    return new(ServeSnapshotState.Stale, $"{path} was removed");
                }

                if (current != stamp)
                {
                    return new(ServeSnapshotState.Stale, $"{path} changed");
                }
            }

            var added = live.Keys.FirstOrDefault(path => !_files.ContainsKey(path));
            return added is null ? new(ServeSnapshotState.Fresh, null) : new(ServeSnapshotState.Stale, $"{added} was added");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(ServeSnapshotState.Stale, "a file changed while it was being checked");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(ServeSnapshotState.Unavailable, exception.Message.TrimEnd('.'));
        }
    }

    private static SortedDictionary<string, FileStamp> Scan(string root)
    {
        var files = new SortedDictionary<string, FileStamp>(StringComparer.Ordinal);
        Walk(new DirectoryInfo(root), string.Empty, files);
        return files;

        static void Walk(DirectoryInfo directory, string prefix, SortedDictionary<string, FileStamp> files)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                var relative = prefix + entry.Name;
                if (entry is DirectoryInfo child)
                {
                    if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        throw new InvalidOperationException($"'{relative}' is a symbolic link or junction; a build output with directory links cannot be snapshotted.");
                    }

                    Walk(child, relative + "/", files);
                }
                else if (prefix.Length > 0 || !string.Equals(entry.Name, ManifestFileName, PathComparison))
                {
                    var file = (FileInfo)entry;
                    files[relative] = new FileStamp(file.Length, file.LastWriteTimeUtc.Ticks);
                }
            }
        }
    }

    private static bool SameFiles(SortedDictionary<string, FileStamp> left, SortedDictionary<string, FileStamp> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var other) && other == pair.Value);

    private static async Task CopyFileAsync(string source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var to = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            await from.CopyToAsync(to, cancellationToken).ConfigureAwait(false);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        }

        File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
    }

    private static async Task WriteManifestAsync(string path, ManifestContent content, CancellationToken cancellationToken)
    {
        var manifest = new
        {
            version = ManifestVersion,
            sourceRoot = content.SourceRoot,
            entry = content.Entry,
            files = content.Files.Select(pair => new { path = pair.Key, length = pair.Value.Length, lastWriteUtcTicks = pair.Value.LastWriteUtcTicks }),
        };
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, manifest, new JsonSerializerOptions { WriteIndented = true }, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryLoad(string manifestPath, out ServeSnapshot? snapshot, out string? entry, out string? reason)
    {
        snapshot = null;
        entry = null;
        try
        {
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.GetProperty("version").GetInt32() != ManifestVersion)
            {
                reason = $"The manifest version is not supported (expected {ManifestVersion}).";
                return false;
            }

            var sourceRoot = root.GetProperty("sourceRoot").GetString();
            entry = root.GetProperty("entry").GetString();
            if (!IsValidManifestTarget(sourceRoot, entry))
            {
                reason = "The manifest has no valid source root or entry.";
                return false;
            }

            var files = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
            foreach (var file in root.GetProperty("files").EnumerateArray())
            {
                files[file.GetProperty("path").GetString()!] = new FileStamp(file.GetProperty("length").GetInt64(), file.GetProperty("lastWriteUtcTicks").GetInt64());
            }

            snapshot = new ServeSnapshot(TrimSeparators(sourceRoot!), files);
            reason = null;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            reason = $"The manifest '{manifestPath}' is unreadable: {exception.Message}";
            return false;
        }
    }

    private static bool IsValidManifestTarget(string? sourceRoot, string? entry) =>
        !string.IsNullOrWhiteSpace(entry) && !string.IsNullOrWhiteSpace(sourceRoot) && Path.IsPathRooted(sourceRoot);

    private static bool Overlaps(string first, string second)
    {
        var a = first + Path.DirectorySeparatorChar;
        var b = second + Path.DirectorySeparatorChar;
        return a.StartsWith(b, PathComparison) || b.StartsWith(a, PathComparison);
    }

    private static string TrimSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        return path.Length > root.Length ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : path;
    }

    private static void Discard(string directory, bool created)
    {
        try
        {
            if (created)
            {
                Directory.Delete(directory, recursive: true);
                return;
            }

            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo child)
                {
                    child.Delete(recursive: true);
                }
                else
                {
                    entry.Delete();
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct FileStamp(long Length, long LastWriteUtcTicks);

    private readonly record struct ManifestContent(string SourceRoot, string Entry, SortedDictionary<string, FileStamp> Files);
}
