using System.Reflection;
using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;

namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// Sets up Hangfire.Console's console context on a synthesized <see cref="PerformContext"/> and reads the progress bars back.
/// </summary>
/// <remarks>
/// Hangfire.Console is detected by assembly name at run time, so this library takes no package reference to it. Its console
/// context is installed by an internal server filter, and the lines it writes live in an internal storage layout, so this is
/// pinned by reflection to the 1.4.3 layout; when the assembly is absent or a member does not match, nothing is captured.
/// </remarks>
internal sealed class HangfireConsoleProgress
{
    private const string AssemblyName = "Hangfire.Console";

    private readonly IStorageConnection _connection;
    private readonly string _setKey;

    private HangfireConsoleProgress(IStorageConnection connection, string setKey)
    {
        _connection = connection;
        _setKey = setKey;
    }

    public static bool IsCompatible(Assembly? assembly) => Layout.TryCreate(assembly, out _);

    public static HangfireConsoleProgress? TryStart(PerformContext context)
    {
        try
        {
            if (!Layout.TryCreate(FindAssembly(), out var layout))
            {
                return null;
            }

            var connection = context.Connection;
            var startedAt = DateTime.UtcNow;
            var jobId = connection.CreateExpiredJob(context.BackgroundJob.Job, new Dictionary<string, string>(), startedAt, TimeSpan.FromHours(1));
            using (var transaction = connection.CreateWriteTransaction())
            {
                transaction.SetJobState(jobId, new SyntheticProcessingState(startedAt));
                transaction.Commit();
            }

            // The filter reads the job id and state from the context it is given; a second context carries the id
            // storage assigned, so the job's own BackgroundJob.Id stays what it is today.
            var shadow = new PerformContext(context.Storage, connection, new BackgroundJob(jobId, context.BackgroundJob.Job, startedAt), context.CancellationToken);
            layout.CreateFilter().OnPerforming(new PerformingContext(shadow));
            if (shadow.Items.Count == 0)
            {
                return null;
            }

            foreach (var item in shadow.Items)
            {
                context.Items[item.Key] = item.Value;
            }

            return new HangfireConsoleProgress(connection, layout.GetSetKey(jobId, startedAt));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public IReadOnlyList<HangfireWorkflowProgressEntry> Read()
    {
        try
        {
            return Parse(_connection.GetAllItemsFromSet(_setKey));
        }
        catch (Exception)
        {
            return [];
        }
    }

    // Each set item is JSON {"t": offset, "s": text or bar id, "p": percent, "n": bar name}. A bar's first entry carries
    // the name; later updates repeat the bar id with a new percent.
    private static List<HangfireWorkflowProgressEntry> Parse(IEnumerable<string> items)
    {
        var bars = new List<(string Id, string? Name, double Value, int Updates)>();
        var entries = new List<(double Offset, string Id, string? Name, double Value)>();
        foreach (var item in items)
        {
            using var document = JsonDocument.Parse(item);
            var root = document.RootElement;
            if (!root.TryGetProperty("p", out var value) || value.ValueKind != JsonValueKind.Number
                || !root.TryGetProperty("s", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { } barId)
            {
                continue;
            }

            var name = root.TryGetProperty("n", out var nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() : null;
            var offset = root.TryGetProperty("t", out var offsetElement) && offsetElement.ValueKind == JsonValueKind.Number ? offsetElement.GetDouble() : 0;
            entries.Add((offset, barId, name, value.GetDouble()));
        }

        foreach (var (_, id, name, value) in entries.OrderBy(static entry => entry.Offset))
        {
            var index = bars.FindIndex(bar => bar.Id == id);
            if (index < 0)
            {
                bars.Add((id, name, value, 1));
            }
            else
            {
                var bar = bars[index];
                bars[index] = (id, bar.Name ?? name, value, bar.Updates + 1);
            }
        }

        return bars
            .Select(static bar => new HangfireWorkflowProgressEntry(string.IsNullOrEmpty(bar.Name) ? "bar-" + bar.Id : bar.Name!, bar.Value, bar.Updates))
            .ToList();
    }

    private static Assembly? FindAssembly()
    {
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(loaded.GetName().Name, AssemblyName, StringComparison.Ordinal))
            {
                return loaded;
            }
        }

        try
        {
            return Assembly.Load(new System.Reflection.AssemblyName(AssemblyName));
        }
        catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    private sealed class Layout(ConstructorInfo optionsConstructor, ConstructorInfo filterConstructor, ConstructorInfo idConstructor, MethodInfo setKeyMethod)
    {
        public static bool TryCreate(Assembly? assembly, out Layout layout)
        {
            layout = null!;
            if (assembly is null || !string.Equals(assembly.GetName().Name, AssemblyName, StringComparison.Ordinal))
            {
                return false;
            }

            var optionsType = assembly.GetType("Hangfire.Console.ConsoleOptions", throwOnError: false);
            var filterType = assembly.GetType("Hangfire.Console.Server.ConsoleServerFilter", throwOnError: false);
            var idType = assembly.GetType("Hangfire.Console.Serialization.ConsoleId", throwOnError: false);
            var idExtensionsType = assembly.GetType("Hangfire.Console.Storage.ConsoleIdExtensions", throwOnError: false);
            if (optionsType is null || filterType is null || idType is null || idExtensionsType is null
                || !typeof(IServerFilter).IsAssignableFrom(filterType))
            {
                return false;
            }

            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var optionsConstructor = optionsType.GetConstructor(Type.EmptyTypes);
            var filterConstructor = filterType.GetConstructor(Any, null, [optionsType], null);
            var idConstructor = idType.GetConstructor(Any, null, [typeof(string), typeof(DateTime)], null);
            var setKeyMethod = idExtensionsType.GetMethod("GetSetKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, [idType], null);
            if (optionsConstructor is null || filterConstructor is null || idConstructor is null || setKeyMethod is null || setKeyMethod.ReturnType != typeof(string))
            {
                return false;
            }

            layout = new Layout(optionsConstructor, filterConstructor, idConstructor, setKeyMethod);
            return true;
        }

        public IServerFilter CreateFilter() => (IServerFilter)filterConstructor.Invoke([optionsConstructor.Invoke(null)]);

        public string GetSetKey(string jobId, DateTime startedAt) =>
            (string)setKeyMethod.Invoke(null, [idConstructor.Invoke([jobId, startedAt])])!;
    }

    private sealed class SyntheticProcessingState(DateTime startedAt) : IState
    {
        public string Name => ProcessingState.StateName;

        public string? Reason => null;

        public bool IsFinal => false;

        public bool IgnoreJobLoadException => false;

        public Dictionary<string, string> SerializeData() => new()
        {
            ["StartedAt"] = JobHelper.SerializeDateTime(startedAt),
            ["ServerId"] = "agent-surface",
            ["WorkerId"] = "agent-surface",
        };
    }
}
