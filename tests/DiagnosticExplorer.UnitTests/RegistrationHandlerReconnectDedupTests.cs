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
///     A retry that follows a reconnect must still join the first run. OpenHub builds a new adapter
///     for every connection, so the request ids the first adapter saw have to outlive it.
/// </summary>
[Collection(DiagnosticConfigurationCollection.Name)]
public sealed class RegistrationHandlerReconnectDedupTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly CountingTarget _target = new();

    public RegistrationHandlerReconnectDedupTests() =>
        DiagnosticManager.Register(_target, "Reconnect", "RegistrationHandlerReconnectDedupTests");

    public void Dispose() => DiagnosticManager.Unregister(_target);

    [Fact]
    public async Task ARequestIdSeenBeforeAReconnect_IsNotRunAgainByTheReplacementAdapter()
    {
        RegistrationHandler handler = new("https://unused.invalid/diagnostics", new Registration());
        MethodInfo createAdapter = typeof(RegistrationHandler).GetMethod(
            "CreateAdapter",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        IDisposable before = (IDisposable)createAdapter.Invoke(handler, [NewHub()])!;
        IDisposable after = (IDisposable)createAdapter.Invoke(handler, [NewHub()])!;

        OperationResponse first = await Execute(before, "retry-after-reconnect")
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        before.Dispose();
        OperationResponse retry = await Execute(after, "retry-after-reconnect")
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        _target.Calls.Should().Be(1, "the body ran once, on the first adapter");
        retry.Should().BeSameAs(first);
        after.Dispose();
    }

    private static Task<OperationResponse> Execute(IDisposable adapter, string requestId)
    {
        object?[] args =
        [
            requestId,
            Array.Empty<string>(),
            "RegistrationHandlerReconnectDedupTests|Reconnect",
            "Run()",
            Array.Empty<string>(),
            CancellationToken.None,
        ];
        return (Task<OperationResponse>)adapter.GetType().GetMethod("ExecuteOperation")!.Invoke(adapter, args)!;
    }

    private static HubConnection NewHub() =>
        Substitute.For<HubConnection>(
            Substitute.For<IConnectionFactory>(),
            Substitute.For<IHubProtocol>(),
            new IPEndPoint(IPAddress.Loopback, 5000),
            Substitute.For<IServiceProvider>(),
            NullLoggerFactory.Instance
        );

    private sealed class CountingTarget
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        [DiagnosticMethod]
        public void Run() => Interlocked.Increment(ref _calls);
    }
}
