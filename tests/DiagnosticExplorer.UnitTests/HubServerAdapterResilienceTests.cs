using System.Collections;
using System.Net;
using System.Reflection;
using AwesomeAssertions;
using DiagnosticExplorer.Logging;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     The agent's request gate, its dedup retention, and the event-stream re-subscribe loop. Each
///     is a loop or gate that a happy first iteration never exercises (D5, D6, D2).
/// </summary>
[Collection(DiagnosticConfigurationCollection.Name)]
public sealed class HubServerAdapterResilienceTests : IDisposable
{
    private static readonly Type AdapterType = typeof(RegistrationHandler).Assembly.GetType(
        "DiagnosticExplorer.HubServerAdapter"
    ) ?? throw new InvalidOperationException("DiagnosticExplorer.HubServerAdapter not found");

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly GateTarget _target = new();

    public HubServerAdapterResilienceTests() =>
        DiagnosticManager.Register(_target, "Resilience", "HubServerAdapterResilienceTests");

    public void Dispose()
    {
        _target.Release();
        DiagnosticManager.Unregister(_target);
    }

    // ---- D5: the request gate ----

    [Fact]
    public async Task RequestGate_IsHeldWhileAnActionRuns_AndReleasedWhenItFinishes()
    {
        using IDisposable adapter = CreateAdapter(CreateHubSubstitute(), null, null);
        SemaphoreSlim gate = ReadField<SemaphoreSlim>(adapter, "_requestGate");

        Task<OperationResponse> running = Execute(adapter, "gate-1", nameof(GateTarget.Block));
        await _target.Started.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        gate.CurrentCount.Should().Be(0, "a running action holds the gate so no second action overlaps it");

        _target.Release();
        await running.WaitAsync(Bound, TestContext.Current.CancellationToken);

        gate.CurrentCount.Should().Be(1);
    }

    [Fact]
    public async Task AnActionThatThrows_ReleasesTheGateForTheNextRequest()
    {
        using IDisposable adapter = CreateAdapter(CreateHubSubstitute(), null, null);
        MethodInfo run = AdapterType
            .GetMethod("Run", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(int));

        Task<int> faulted =
            (Task<int>)run.Invoke(adapter, [(Func<int>)(() => throw new InvalidOperationException("boom"))])!;
        Func<Task> failing = () => faulted.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await failing.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");

        Task<int> followUp = (Task<int>)run.Invoke(adapter, [(Func<int>)(() => 7)])!;

        (await followUp.WaitAsync(Bound, TestContext.Current.CancellationToken)).Should().Be(7);
    }

    // ---- D2: dedup retention ----

    [Fact]
    public async Task RetainedRequestIds_AreCapped()
    {
        using IDisposable adapter = CreateAdapter(CreateHubSubstitute(), null, null);
        IDictionary requests = ReadField<IDictionary>(adapter, "_requests");

        for (int index = 0; index < 600; index++)
        {
            await Execute(adapter, $"cap-{index}", nameof(GateTarget.Quick))
                .WaitAsync(Bound, TestContext.Current.CancellationToken);
        }

        // 512 retained, plus the entry added after the last prune.
        requests.Count.Should().BeInRange(512, 513);
    }

    [Fact]
    public async Task AFailedAttempt_IsRememberedAndNotRunAgainForTheSameRequestId()
    {
        using IDisposable adapter = CreateAdapter(CreateHubSubstitute(), null, null);

        OperationResponse first = await Execute(adapter, "faulty-1", nameof(GateTarget.Fail))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        OperationResponse retry = await Execute(adapter, "faulty-1", nameof(GateTarget.Fail))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        first.IsSuccess.Should().BeFalse();
        retry.Should().BeSameAs(first);
        _target.FailCalls.Should().Be(1);
    }

    // ---- D6: the event-stream re-subscribe loop ----

    [Fact]
    public async Task ASupersededSubscription_IsReplacedImmediately()
    {
        LogEventStore store = new(new LogEventRetentionOptions().WithMaxEvents(5));
        InitializationProbe probe = new();
        HubConnection hub = CreateHubSubstitute();
        probe.Attach(hub);
        using IDisposable adapter = CreateAdapter(hub, store, new FakeTimeProvider());

        await Subscribe(adapter);
        await probe.FirstSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        store.ConfigureRouting(new LogStreamRoutingConfiguration());
        probe.ReleaseFirst();

        await probe.SecondSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        probe.SecondInitialization.Should().NotBeNull("the stream took a fresh subscription");
    }

    [Fact]
    public async Task AnOverrunSubscription_IsReplacedOnlyAfterTheBackOff_AndRecoversWhatItMissed()
    {
        const int published = 12;
        TimerSignallingClock clock = new();
        LogEventStore store = new(new LogEventRetentionOptions().WithMaxEvents(5));
        InitializationProbe probe = new();
        HubConnection hub = CreateHubSubstitute();
        probe.Attach(hub);
        using IDisposable adapter = CreateAdapter(hub, store, clock);

        await Subscribe(adapter);
        await probe.FirstSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        foreach (int index in Enumerable.Range(0, published))
        {
            // Nothing reads the blocked subscription, so a capacity of five overruns.
            store.Publish(new EventSinkLogEvent("App", LogLevel.Information, $"event-{index}"));
        }

        probe.ReleaseFirst();

        // The back-off is a timer on the injected clock; without one the loop is a hot loop and
        // this wait never completes.
        await clock.TimerCreated.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        probe.SecondSeen.Task.IsCompleted.Should().BeFalse("the back-off has not elapsed yet");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await probe.SecondSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        probe.SecondInitialization!.HighWatermark.Should().Be(published);
    }

    private sealed class TimerSignallingClock : FakeTimeProvider
    {
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            TimerCreated.TrySetResult();
            return timer;
        }
    }

    private static Task Subscribe(IDisposable adapter) =>
        (Task)AdapterType.GetMethod("SubscribeEvents")!.Invoke(adapter, [])!;

    private static Task<OperationResponse> Execute(IDisposable adapter, string requestId, string method)
    {
        object?[] args =
        [
            requestId,
            Array.Empty<string>(),
            "HubServerAdapterResilienceTests|Resilience",
            $"{method}()",
            Array.Empty<string>(),
            CancellationToken.None,
        ];

        return (Task<OperationResponse>)AdapterType.GetMethod("ExecuteOperation")!.Invoke(adapter, args)!;
    }

    private static T ReadField<T>(object instance, string name)
        where T : class =>
        (T)AdapterType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static HubConnection CreateHubSubstitute() =>
        Substitute.For<HubConnection>(
            Substitute.For<IConnectionFactory>(),
            Substitute.For<IHubProtocol>(),
            new IPEndPoint(IPAddress.Loopback, 5000),
            Substitute.For<IServiceProvider>(),
            NullLoggerFactory.Instance
        );

    private static IDisposable CreateAdapter(HubConnection hub, LogEventStore? store, TimeProvider? clock) =>
        (IDisposable)Activator.CreateInstance(AdapterType, hub, store, null, clock, null, null)!;

    /// <summary>Counts InitializeLogStream calls, holding the first one open until released.</summary>
    private sealed class InitializationProbe
    {
        private readonly TaskCompletionSource<object?> _firstGate = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _initializations;

        public TaskCompletionSource FirstSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LogStreamInitialization? SecondInitialization { get; private set; }

        public void ReleaseFirst() => _firstGate.TrySetResult(null);

        public void Attach(HubConnection hub)
        {
            hub.InvokeCoreAsync(Arg.Any<string>(), Arg.Any<Type>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (call.ArgAt<string>(0) != nameof(IDiagnosticHubServer.InitializeLogStream))
                    {
                        return Task.FromResult<object?>(null);
                    }

                    int sequence = Interlocked.Increment(ref _initializations);
                    if (sequence == 1)
                    {
                        FirstSeen.TrySetResult();
                        return _firstGate.Task;
                    }

                    if (sequence == 2)
                    {
                        SecondInitialization = (LogStreamInitialization)call.ArgAt<object?[]>(2)[0]!;
                        SecondSeen.TrySetResult();
                    }

                    return Task.FromResult<object?>(null);
                });
        }
    }

    private sealed class GateTarget
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _failCalls;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int FailCalls => Volatile.Read(ref _failCalls);

        public void Release() => _release.Set();

        [DiagnosticMethod]
        public void Block()
        {
            Started.TrySetResult();
            _release.Wait(Bound);
        }

        [DiagnosticMethod]
        public void Quick()
        {
            // Deliberately does nothing: it exists to be a cheap action to count.
        }

        [DiagnosticMethod]
        public void Fail()
        {
            Interlocked.Increment(ref _failCalls);
            throw new InvalidOperationException("deliberate operation failure");
        }
    }
}
