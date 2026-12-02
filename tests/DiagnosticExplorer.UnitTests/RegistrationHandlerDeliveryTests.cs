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
///     The agent's log delivery loop must survive a failed batch and must be stoppable while there
///     is no hub (D11).
/// </summary>
public sealed class RegistrationHandlerDeliveryTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AFailedBatch_DoesNotStopTheLoop_AndALaterBatchIsDelivered()
    {
        using DeliveryCase owner = new();
        owner.FailFirstDelivery = true;
        owner.Handler.Start();
        try
        {
            // Each fifty messages is one count-triggered batch.
            for (int index = 0; index < 50; index++)
            {
                owner.Handler.LogEvent(new DiagnosticMsg { MsgId = "first-" + index });
            }

            await owner.FirstAttempted.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
            for (int index = 0; index < 50; index++)
            {
                owner.Handler.LogEvent(new DiagnosticMsg { MsgId = "second-" + index });
            }

            await owner.SecondDelivered.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

            owner.Deliveries.Select(batch => batch[0]).Should().Equal("first-0", "second-0");
        }
        finally
        {
            await owner.Handler.Stop().WaitAsync(Bound, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Stop_WhileABatchWaitsForAHub_EndsTheLoopInsteadOfHangingOnTheMissingAdapter()
    {
        using DeliveryCase owner = new();
        owner.Handler.Start();
        await owner.Registered.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        // The registration loop is now parked in its renewal delay, so removing the adapter does
        // not trigger a reconnect; only the logging loop notices.
        typeof(RegistrationHandler)
            .GetField("_hubAdapter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(owner.Handler, null);
        for (int index = 0; index < 50; index++)
        {
            owner.Handler.LogEvent(new DiagnosticMsg { MsgId = "orphan-" + index });
        }

        await owner.Handler.Stop().WaitAsync(Bound, TestContext.Current.CancellationToken);

        owner.Deliveries.Should().BeEmpty("there was never a hub to deliver to");
    }

    private sealed class DeliveryCase : IDisposable
    {
        private readonly HubConnection _hub;
        private readonly List<string[]> _deliveries = [];
        private readonly object _sync = new();

        public DeliveryCase()
        {
            Handler = new RegistrationHandler("https://unused.invalid/diagnostics", new Registration());
            _hub = Substitute.For<HubConnection>(
                Substitute.For<IConnectionFactory>(),
                Substitute.For<IHubProtocol>(),
                new IPEndPoint(IPAddress.Loopback, 5000),
                Substitute.For<IServiceProvider>(),
                NullLoggerFactory.Instance
            );
            _hub.InvokeCoreAsync(Arg.Any<string>(), Arg.Any<Type>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
                .Returns(call => Respond(call.Arg<string>(), call.Arg<object?[]>()));
            Type adapterType = typeof(RegistrationHandler).Assembly.GetType("DiagnosticExplorer.HubServerAdapter")!;
            object adapter = Activator.CreateInstance(adapterType, _hub, null)!;
            SetField("_hubAdapter", adapter);
            SetField("_connection", _hub);
        }

        public RegistrationHandler Handler { get; }
        public bool FailFirstDelivery { get; set; }
        public TaskCompletionSource FirstAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondDelivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string[][] Deliveries
        {
            get
            {
                lock (_sync)
                {
                    return [.. _deliveries];
                }
            }
        }

        private Task<object?> Respond(string method, object?[] args)
        {
            switch (method)
            {
                case "Register":
                    Registered.TrySetResult();
                    return Task.FromResult<object?>(
                        RpcResult<RegistrationResponse>.Success(new RegistrationResponse(TimeSpan.FromHours(1)))
                    );
                case "Deregister":
                    return Task.FromResult<object?>(RpcResult.Success("deregister"));
                case "LogEvents":
                    int number;
                    lock (_sync)
                    {
                        _deliveries.Add(((DiagnosticMsg[])args[0]!).Select(message => message.MsgId).ToArray());
                        number = _deliveries.Count;
                    }

                    if (number == 1)
                    {
                        FirstAttempted.TrySetResult();
                        if (FailFirstDelivery)
                        {
                            return Task.FromResult<object?>(RpcResult.Fail("log-1", "batch rejected", "detail"));
                        }
                    }
                    else
                    {
                        SecondDelivered.TrySetResult();
                    }

                    return Task.FromResult<object?>(RpcResult.Success("logged"));
                default:
                    throw new InvalidOperationException("Unexpected RPC " + method);
            }
        }

        private void SetField(string name, object value) =>
            typeof(RegistrationHandler)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Handler, value);

        public void Dispose() => _hub.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
