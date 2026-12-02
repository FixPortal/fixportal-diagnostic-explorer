using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     What the shared request ledger and gate promise a retry: an entry lives for the retention
///     window after its action FINISHES (not after it was requested), and one action runs at a time
///     across every adapter a handler builds.
/// </summary>
[Collection(DiagnosticConfigurationCollection.Name)]
public sealed class RequestLedgerTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly Type AdapterType = typeof(RegistrationHandler).Assembly.GetType(
        "DiagnosticExplorer.HubServerAdapter"
    )!;
    private static readonly Type LedgerType = typeof(RegistrationHandler).Assembly.GetType(
        "DiagnosticExplorer.RequestLedger"
    )!;

    private readonly Target _target = new();

    public RequestLedgerTests() => DiagnosticManager.Register(_target, "Ledger", "RequestLedgerTests");

    public void Dispose()
    {
        _target.Release();
        DiagnosticManager.Unregister(_target);
    }

    [Fact]
    public async Task AnActionThatRanLongerThanTheRetention_IsStillAnswerableAfterItFinishes()
    {
        long[] nowMs = [0];
        object ledger = Activator.CreateInstance(LedgerType, (Func<long>)(() => Interlocked.Read(ref nowMs[0])))!;
        using IDisposable adapter = (IDisposable)
            Activator.CreateInstance(AdapterType, Hub(), null, null, null, ledger, null)!;

        Task<OperationResponse> first = Execute(adapter, "slow", nameof(Target.Block));
        await _target.Started.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Interlocked.Exchange(ref nowMs[0], 6 * 60 * 1000);
        _target.Release();
        OperationResponse answered = await first.WaitAsync(Bound, TestContext.Current.CancellationToken);

        OperationResponse retry = await Execute(adapter, "slow", nameof(Target.Block))
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        _target.BlockCalls.Should().Be(1, "the retention runs from completion, so the retry joins the finished run");
        retry.Should().BeSameAs(answered);
    }

    [Fact]
    public async Task TwoAdaptersBuiltByOneHandler_ShareOneRequestGate()
    {
        RegistrationHandler handler = new("https://unused.invalid/diagnostics", new Registration());
        MethodInfo create = typeof(RegistrationHandler).GetMethod(
            "CreateAdapter",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        using IDisposable oldAdapter = (IDisposable)create.Invoke(handler, [Hub()])!;
        using IDisposable newAdapter = (IDisposable)create.Invoke(handler, [Hub()])!;

        Task<OperationResponse> running = Execute(oldAdapter, "a", nameof(Target.Block));
        await _target.Started.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        Gate(newAdapter)
            .CurrentCount.Should()
            .Be(0, "an action still running on the old adapter holds the gate the new one waits on");

        _target.Release();
        await running.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    private static SemaphoreSlim Gate(object adapter) =>
        (SemaphoreSlim)
            AdapterType.GetField("_requestGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(adapter)!;

    private static Task<OperationResponse> Execute(IDisposable adapter, string requestId, string method)
    {
        object?[] args =
        [
            requestId,
            Array.Empty<string>(),
            "RequestLedgerTests|Ledger",
            $"{method}()",
            Array.Empty<string>(),
            CancellationToken.None,
        ];
        return (Task<OperationResponse>)AdapterType.GetMethod("ExecuteOperation")!.Invoke(adapter, args)!;
    }

    private static HubConnection Hub() =>
        Substitute.For<HubConnection>(
            Substitute.For<IConnectionFactory>(),
            Substitute.For<IHubProtocol>(),
            new IPEndPoint(IPAddress.Loopback, 5000),
            Substitute.For<IServiceProvider>(),
            NullLoggerFactory.Instance
        );

    private sealed class Target
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _blockCalls;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BlockCalls => Volatile.Read(ref _blockCalls);

        public void Release() => _release.Set();

        [DiagnosticMethod]
        public void Block()
        {
            Interlocked.Increment(ref _blockCalls);
            Started.TrySetResult();
            _release.Wait(Bound);
        }
    }
}
