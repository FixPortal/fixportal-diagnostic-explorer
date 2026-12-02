using AwesomeAssertions;
using DiagnosticExplorer.Logging;
using Microsoft.Extensions.Logging;

namespace DiagnosticExplorer.UnitTests.Logging;

/// <summary>
///     The sequence is the downstream dedup key, and replay plus live must tile the stream exactly.
///     Both only hold if stamping and fan-out are atomic, which sequential tests cannot see (C1).
/// </summary>
public sealed class LogEventStoreConcurrencyTests
{
    private const int Publishers = 4;
    private const int EventsPerPublisher = 4000;
    private const int Total = Publishers * EventsPerPublisher;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task ConcurrentPublishers_StampEverySequenceExactlyOnce()
    {
        LogEventStore store = CreateStore();
        using ManualResetEventSlim go = new(false);

        Task<long[]>[] publishers = Enumerable
            .Range(0, Publishers)
            .Select(_ => Task.Run(() => PublishAll(store, go)))
            .ToArray();
        go.Set();
        long[] stamped = (await Task.WhenAll(publishers).WaitAsync(Bound, TestContext.Current.CancellationToken))
            .SelectMany(sequences => sequences)
            .ToArray();

        stamped.Order().Should().Equal(Enumerable.Range(1, Total).Select(sequence => (long)sequence));
    }

    [Fact]
    public async Task SubscribingDuringPublishing_ReplayAndLiveTileTheStreamWithoutGapOrDuplicate()
    {
        LogEventStore store = CreateStore();
        using ManualResetEventSlim go = new(false);
        List<LogEventStore.LogEventStoreSubscription> subscriptions = [];

        Task<long[]>[] publishers = Enumerable
            .Range(0, Publishers)
            .Select(_ => Task.Run(() => PublishAll(store, go)))
            .ToArray();
        Task allPublished = Task.WhenAll(publishers);
        go.Set();

        // Subscribe repeatedly while the publishers run, so some snapshots land mid-stream.
        while (!allPublished.IsCompleted && subscriptions.Count < 300)
        {
            subscriptions.Add(store.CreateSubscription(Total));
        }

        await allPublished.WaitAsync(Bound, TestContext.Current.CancellationToken);
        subscriptions.Should().NotBeEmpty();

        foreach (LogEventStore.LogEventStoreSubscription subscription in subscriptions)
        {
            subscription.Dispose();
            long watermark = subscription.Initialization!.HighWatermark;
            long[] replay = subscription.Initialization.ReplayEvents.Select(e => e.Sequence).ToArray();
            List<long> live = [];
            while (subscription.Events.TryRead(out LogStreamEvent? streamEvent))
            {
                live.Add(streamEvent.Sequence);
            }

            replay.Should().Equal(Enumerable.Range(1, (int)watermark).Select(sequence => (long)sequence));
            live.Should()
                .Equal(
                    Enumerable.Range((int)watermark + 1, Total - (int)watermark).Select(sequence => (long)sequence),
                    "every event after the snapshot must reach the subscriber, once, in order"
                );
        }
    }

    private static LogEventStore CreateStore() =>
        new(new LogEventRetentionOptions().WithMaxEvents(Total + 1).WithMaxAge(TimeSpan.FromHours(1)));

    private static long[] PublishAll(LogEventStore store, ManualResetEventSlim go)
    {
        go.Wait();
        long[] sequences = new long[EventsPerPublisher];
        for (int index = 0; index < sequences.Length; index++)
        {
            sequences[index] = store.Publish(new EventSinkLogEvent("App", LogLevel.Information, "m"));
        }

        return sequences;
    }
}
