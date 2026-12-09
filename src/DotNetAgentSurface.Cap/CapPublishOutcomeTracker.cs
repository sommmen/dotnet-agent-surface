using System.Collections.Concurrent;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Cap;

internal sealed class CapPublishOutcomeTracker(IOptions<CapPublisherRuntimeOptions> options, int maxRetainedEntries) : ICapPublishOutcomeTracker
{
    private const int DefaultMaxRetainedEntries = 1000;
    internal const string UnconfirmedError = "stored, not confirmed sent";
    internal const string UncommittedError = "stored, not sent: the transaction was not committed";

    private static readonly AsyncLocal<CapPublishScope?> CurrentScope = new();

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();
    private readonly Lock _trimLock = new();
    private readonly CapPublisherRuntimeOptions _options = options.Value;

    public CapPublishOutcomeTracker(IOptions<CapPublisherRuntimeOptions> options)
        : this(options, DefaultMaxRetainedEntries)
    {
    }

    public bool IsEnabled => _options.Enabled;

    public string? DisabledReason => _options.Enabled ? null : _options.DisabledReason;

    internal TimeSpan FlushTimeout => _options.FlushTimeout;

    internal static CapPublishScope? Scope
    {
        get => CurrentScope.Value;
        set => CurrentScope.Value = value;
    }

    public CapPublishEvents Snapshot() => Group(_order.Distinct());

    public async Task<CapPublishedEvent?> WaitForOutcomeAsync(string messageId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue(messageId, out var entry))
        {
            return null;
        }

        try
        {
            await entry.Outcome.Task.WaitAsync(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }

        return entry.ToEvent();
    }

    public async Task<CapPublishEvents> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await WaitForInFlightAsync(_entries.Values, timeout, cancellationToken).ConfigureAwait(false);
        return Snapshot();
    }

    internal async Task<CapPublishEvents?> FlushScopeAsync(CapPublishScope scope, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var ids = scope.Ids;
        if (ids.Count == 0)
        {
            return null;
        }

        var entries = ids.Select(id => _entries.TryGetValue(id, out var entry) ? entry : null).OfType<Entry>().ToArray();
        await WaitForInFlightAsync(entries, timeout, cancellationToken).ConfigureAwait(false);
        return Group(ids);
    }

    internal void RecordStored(string messageId, string? topic)
    {
        var entry = Touch(messageId, topic);
        lock (entry)
        {
            entry.IsStored = true;
        }
    }

    internal void RecordEnqueued(MediumMessage message)
    {
        var entry = Touch(message.Origin.GetId(), message.Origin.GetName());
        lock (entry)
        {
            entry.IsInFlight = true;
        }
    }

    internal void RecordScheduled(MediumMessage message, DateTime publishTime)
    {
        var entry = Touch(message.Origin.GetId(), message.Origin.GetName());
        lock (entry)
        {
            entry.DelayedUntil = new DateTimeOffset(publishTime.ToUniversalTime(), TimeSpan.Zero);
        }

        Resolve(entry, CapPublishStatus.Scheduled, null);
    }

    internal void RecordSkipped(MediumMessage message, string? reason) =>
        Resolve(Touch(message.Origin.GetId(), message.Origin.GetName()), CapPublishStatus.Skipped, reason);

    internal void RecordSent(MediumMessage message) =>
        Resolve(Touch(message.Origin.GetId(), message.Origin.GetName()), CapPublishStatus.Sent, null);

    internal void RecordFailed(MediumMessage message, Exception? exception) =>
        Resolve(Touch(message.Origin.GetId(), message.Origin.GetName()), CapPublishStatus.Failed, FirstLine(exception?.GetBaseException().Message) ?? "The send failed.");

    internal static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var end = text.IndexOfAny(['\r', '\n']);
        return (end < 0 ? text : text[..end]).Trim();
    }

    private static async Task WaitForInFlightAsync(IEnumerable<Entry> entries, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pending = entries.Where(static entry => entry.IsInFlight && !entry.Outcome.Task.IsCompleted).Select(static entry => entry.Outcome.Task).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private CapPublishEvents Group(IEnumerable<string> ids)
    {
        var published = new List<CapPublishedEvent>();
        var failed = new List<CapPublishedEvent>();
        var pending = new List<CapPublishedEvent>();
        foreach (var id in ids)
        {
            if (!_entries.TryGetValue(id, out var entry))
            {
                continue;
            }

            var item = entry.ToEvent();
            (item.Status switch
            {
                CapPublishStatus.Sent or CapPublishStatus.Scheduled => published,
                CapPublishStatus.Failed => failed,
                _ => pending,
            }).Add(item);
        }

        return new CapPublishEvents(published, failed, pending);
    }

    private Entry Touch(string messageId, string? topic)
    {
        var entry = _entries.GetOrAdd(messageId, static id => new Entry(id));
        var scope = Scope;
        lock (entry)
        {
            if (!string.IsNullOrEmpty(topic))
            {
                entry.Topic = topic;
            }

            if (!entry.IsListed)
            {
                entry.IsListed = true;
                _order.Enqueue(messageId);
                Trim();
            }

            if (scope is not null && entry.Scope is null)
            {
                entry.Scope = scope;
                scope.Add(messageId);
            }
        }

        return entry;
    }

    private void Trim()
    {
        lock (_trimLock)
        {
            while (_order.Count > maxRetainedEntries && _order.TryDequeue(out var oldest))
            {
                // An evicted entry that is still unresolved (rolled back, hung, never dispatched) reports
                // Stored so its waiters return instead of hanging on an outcome nobody will set.
                if (_entries.TryRemove(oldest, out var entry))
                {
                    entry.Outcome.TrySetResult(CapPublishStatus.Stored);
                }
            }
        }
    }

    private static void Resolve(Entry entry, CapPublishStatus status, string? error)
    {
        lock (entry)
        {
            entry.Status = status;
            entry.Error = error;
        }

        entry.Outcome.TrySetResult(status);
    }

    private sealed class Entry(string messageId)
    {
        public string MessageId { get; } = messageId;

        public string Topic { get; set; } = string.Empty;

        public CapPublishStatus? Status { get; set; }

        public string? Error { get; set; }

        public DateTimeOffset? DelayedUntil { get; set; }

        public bool IsStored { get; set; }

        public bool IsInFlight { get; set; }

        public bool IsListed { get; set; }

        public CapPublishScope? Scope { get; set; }

        public TaskCompletionSource<CapPublishStatus> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CapPublishedEvent ToEvent()
        {
            lock (this)
            {
                return Status is { } status
                    ? new CapPublishedEvent(MessageId, Topic, status, Error, DelayedUntil)
                    : new CapPublishedEvent(MessageId, Topic, CapPublishStatus.Stored, IsInFlight ? UnconfirmedError : UncommittedError);
            }
        }
    }
}

internal sealed class CapPublishScope(CapPublishScope? parent)
{
    private readonly List<string> _ids = [];

    public CapPublishScope? Parent { get; } = parent;

    public IReadOnlyList<string> Ids
    {
        get
        {
            lock (_ids)
            {
                return _ids.ToArray();
            }
        }
    }

    public void Add(string messageId)
    {
        lock (_ids)
        {
            _ids.Add(messageId);
        }
    }
}
