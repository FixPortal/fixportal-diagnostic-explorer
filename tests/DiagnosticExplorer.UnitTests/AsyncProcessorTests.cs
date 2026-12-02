using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using DiagnosticExplorer.Log4Net;
using log4net.Core;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     <see cref="AsyncProcessor" /> runs a bounded queue in front of the forwarding
///     appenders. When the queue is full, Discard mode must drop the incoming event while
///     Block mode must apply back-pressure until space frees up — picking the wrong one
///     either loses logs silently or stalls the host app's logging threads. The tests are
///     event-driven (TaskCompletionSource-gated worker), no sleeps. The timeout-expiry
///     branch of Close is deliberately out of scope: its waits are hardcoded 5s/1s
///     literals, so covering them costs seconds for no signal. (DE-11)
/// </summary>
public class AsyncProcessorTests
{
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Append_WhenQueueFullInDiscardMode_DropsIncomingEvent()
    {
        var forwardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForward = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new ConcurrentQueue<LoggingEvent>();

        using var processor = new AsyncProcessor(BufferOverflowMode.Discard, bufferSize: 1, e =>
        {
            forwardStarted.TrySetResult();
            releaseForward.Task.GetAwaiter().GetResult();
            received.Enqueue(e);
        });
        processor.Start();

        var first = TestLoggingEvents.NewEvent("first");
        var second = TestLoggingEvents.NewEvent("second");
        var third = TestLoggingEvents.NewEvent("third");

        processor.Append(first);
        await forwardStarted.Task.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken); // worker holds "first", queue empty

        processor.Append(second); // fills the size-1 queue
        processor.Append(third); // queue full: must be dropped in Discard mode

        releaseForward.SetResult();
        processor.Close();

        received.Should().HaveCount(2);
        received.Should().Contain(e => ReferenceEquals(e, first));
        received.Should().Contain(e => ReferenceEquals(e, second));
        received.Should().NotContain(e => ReferenceEquals(e, third));
    }

    [Fact]
    public async Task Append_WhenQueueFullInBlockMode_WaitsUntilSpaceFreesUp()
    {
        var forwardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForward = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new ConcurrentQueue<LoggingEvent>();

        using var processor = new AsyncProcessor(BufferOverflowMode.Block, bufferSize: 1, e =>
        {
            forwardStarted.TrySetResult();
            releaseForward.Task.GetAwaiter().GetResult();
            received.Enqueue(e);
        });
        processor.Start();

        var first = TestLoggingEvents.NewEvent("first");
        var second = TestLoggingEvents.NewEvent("second");
        var third = TestLoggingEvents.NewEvent("third");

        processor.Append(first);
        await forwardStarted.Task.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken); // worker holds "first", queue empty

        processor.Append(second); // fills the size-1 queue
        Action<LoggingEvent> append = processor.Append;

        // A dedicated thread so its OS-level state is observable: a thread parked inside the
        // blocking Add() reports WaitSleepJoin, which an unscheduled Task or a thread that has
        // merely announced it is about to call Append cannot fake. Poll that state (generous
        // ceiling) until the thread is either parked or has finished; a non-blocking Block mode
        // finishes, and the assertions below fail.
        var blockedAppend = new Thread(() => append(third)) { IsBackground = true };
        blockedAppend.Start();
        // Capture the observation inside the poll: a parked thread can briefly spin before it
        // parks again, so re-reading ThreadState afterwards is racy.
        var observedParked = false;
        SpinWait.SpinUntil(
            () =>
            {
                observedParked = blockedAppend.ThreadState.HasFlag(ThreadState.WaitSleepJoin);
                return observedParked || !blockedAppend.IsAlive;
            },
            GuardTimeout
        );

        observedParked.Should().BeTrue("the append thread must park inside the blocking Add");
        blockedAppend.IsAlive.Should().BeTrue("Block mode must not return while the queue is full");

        releaseForward.SetResult();
        blockedAppend.Join(GuardTimeout).Should().BeTrue();
        processor.Close();

        received.Should().HaveCount(3);
        received.Should().Contain(e => ReferenceEquals(e, first));
        received.Should().Contain(e => ReferenceEquals(e, second));
        received.Should().Contain(e => ReferenceEquals(e, third));
    }

    // ---- D20: Close, forwarder isolation and post-Close drops ----

    [Fact]
    public async Task Close_FlushesEveryQueuedEventBeforeItReturns()
    {
        var forwardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var received = new ConcurrentQueue<LoggingEvent>();
        using var processor = new AsyncProcessor(BufferOverflowMode.Block, bufferSize: 100, e =>
        {
            forwardStarted.TrySetResult();
            release.Wait(GuardTimeout);
            received.Enqueue(e);
        });
        processor.Start();
        foreach (var index in Enumerable.Range(0, 5))
        {
            processor.Append(TestLoggingEvents.NewEvent($"event-{index}"));
        }

        await forwardStarted.Task.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);
        Task close = Task.Run(processor.Close, TestContext.Current.CancellationToken);

        // Close has stopped intake once the queue refuses new items; only then is the worker let go,
        // so the queued events can only reach `received` through Close's own wait.
        var queue =
            (BlockingCollection<LoggingEventContext>)
                typeof(AsyncProcessor)
                    .GetField("_loggingEvents", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(processor)!;
        SpinWait.SpinUntil(() => queue.IsAddingCompleted, GuardTimeout).Should().BeTrue();
        release.Set();
        await close.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);

        received.Should().HaveCount(5, "Close returns only once the queue has drained");
    }

    [Fact]
    public void AForwarderThatThrows_DoesNotStopLaterEventsBeingForwarded()
    {
        var received = new ConcurrentQueue<string>();
        using var processor = new AsyncProcessor(BufferOverflowMode.Block, bufferSize: 10, e =>
        {
            if (e.RenderedMessage == "poison")
            {
                throw new InvalidOperationException("forwarder fault");
            }

            received.Enqueue(e.RenderedMessage ?? string.Empty);
        });
        processor.Start();

        processor.Append(TestLoggingEvents.NewEvent("before"));
        processor.Append(TestLoggingEvents.NewEvent("poison"));
        processor.Append(TestLoggingEvents.NewEvent("after"));
        processor.Close();

        received.Should().Equal("before", "after");
    }

    [Fact]
    public void Append_AfterClose_IsDroppedWithoutThrowing()
    {
        var received = new ConcurrentQueue<LoggingEvent>();
        using var processor = new AsyncProcessor(BufferOverflowMode.Discard, bufferSize: 10, received.Enqueue);
        processor.Start();
        processor.Close();

        Action append = () => processor.Append(TestLoggingEvents.NewEvent("late"));

        append.Should().NotThrow();
        received.Should().BeEmpty();
    }

    /// <summary>
    ///     A forwarder that never returns must not hang shutdown: Close gives up after its bounded
    ///     waits (5 s to flush, then 1 s after cancelling). The waits are literals, so this costs
    ///     about six seconds of real time.
    /// </summary>
    [Fact]
    public async Task Close_WhenTheForwarderNeverReturns_GivesUpInsteadOfHangingShutdown()
    {
        var forwardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var neverReleased = new ManualResetEventSlim(false);
        using var processor = new AsyncProcessor(BufferOverflowMode.Block, bufferSize: 10, _ =>
        {
            forwardStarted.TrySetResult();
            neverReleased.Wait(TimeSpan.FromSeconds(30));
        });
        processor.Start();
        processor.Append(TestLoggingEvents.NewEvent("stuck"));
        await forwardStarted.Task.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);

        try
        {
            Task close = Task.Run(processor.Close, TestContext.Current.CancellationToken);

            await close.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            close.IsCompletedSuccessfully.Should().BeTrue("Close gave up on the stuck forwarder");
        }
        finally
        {
            neverReleased.Set();
        }
    }
}
