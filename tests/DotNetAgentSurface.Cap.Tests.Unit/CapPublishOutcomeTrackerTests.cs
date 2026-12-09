using System.Diagnostics;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Cap.Tests.Unit;

public sealed class CapPublishOutcomeTrackerTests
{
    private const int Limit = 4;

    private static CapPublishOutcomeTracker CreateTracker(int limit = Limit) =>
        new(Options.Create(new CapPublisherRuntimeOptions()), limit);

    private static MediumMessage Message(string id) => new()
    {
        DbId = id,
        Origin = new Message(new Dictionary<string, string?> { [Headers.MessageId] = id, [Headers.MessageName] = "orders.created" }, null),
        Content = string.Empty,
    };

    private static int RetainedCount(CapPublishOutcomeTracker tracker)
    {
        var events = tracker.Snapshot();
        return events.Published.Count + events.Failed.Count + events.Pending.Count;
    }

    [Fact]
    public async Task An_unresolved_entry_at_the_head_is_evicted_once_over_the_limit_and_its_waiter_completes_as_Stored()
    {
        var tracker = CreateTracker();
        tracker.RecordStored("rolled-back", "orders.created");
        var waiter = tracker.WaitForOutcomeAsync("rolled-back", TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var stopwatch = Stopwatch.StartNew();

        for (var i = 0; i < Limit * 3; i++)
        {
            tracker.RecordSent(Message($"sent-{i}"));
        }

        var outcome = await waiter;
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"waiter took {stopwatch.Elapsed}");
        Assert.NotNull(outcome);
        Assert.Equal(CapPublishStatus.Stored, outcome.Status);
        Assert.True(RetainedCount(tracker) <= Limit, $"retained {RetainedCount(tracker)}");
    }

    [Fact]
    public async Task Concurrent_publishes_keep_the_tracker_bounded_and_every_waiter_sees_its_own_outcome()
    {
        var tracker = CreateTracker();
        var mismatches = 0;
        var evictedBeforeWaiting = 0;
        var sent = 0;

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = TestContext.Current.CancellationToken };
        await Parallel.ForAsync(0, 2000, parallelOptions, async (i, cancellationToken) =>
        {
            var message = Message($"message-{i}");
            tracker.RecordEnqueued(message);
            var waiter = tracker.WaitForOutcomeAsync($"message-{i}", TimeSpan.FromSeconds(10), cancellationToken);
            tracker.RecordSent(message);
            var outcome = await waiter;
            if (outcome is null)
            {
                Interlocked.Increment(ref evictedBeforeWaiting);
            }
            else if (outcome.MessageId != $"message-{i}" || outcome.Status is not (CapPublishStatus.Sent or CapPublishStatus.Stored))
            {
                Interlocked.Increment(ref mismatches);
            }
            else if (outcome.Status == CapPublishStatus.Sent)
            {
                Interlocked.Increment(ref sent);
            }
        });

        Assert.Equal(0, mismatches);
        Assert.True(sent >= 200, $"only {sent} of 2000 waiters observed Sent ({evictedBeforeWaiting} evicted before waiting)");
        Assert.True(RetainedCount(tracker) <= Limit, $"retained {RetainedCount(tracker)}");
    }

    [Fact]
    public async Task Every_waiter_below_the_limit_sees_its_own_Sent_outcome()
    {
        const int count = 500;
        var tracker = CreateTracker(count * 2);
        var wrong = new System.Collections.Concurrent.ConcurrentBag<string>();

        await Parallel.ForAsync(0, count, TestContext.Current.CancellationToken, async (i, cancellationToken) =>
        {
            var message = Message($"message-{i}");
            tracker.RecordEnqueued(message);
            var waiter = tracker.WaitForOutcomeAsync($"message-{i}", TimeSpan.FromSeconds(10), cancellationToken);
            tracker.RecordSent(message);
            var outcome = await waiter;
            if (outcome is null || outcome.MessageId != $"message-{i}" || outcome.Status != CapPublishStatus.Sent)
            {
                wrong.Add($"message-{i}: {outcome?.MessageId} {outcome?.Status}");
            }
        });

        Assert.Empty(wrong);
    }
}
