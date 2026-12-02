using System.Reactive.Subjects;
using AwesomeAssertions;
using Diagnostic.Service.ClientHandlers;
using Diagnostic.Service.Common;
using Diagnostic.Service.Hubs;
using DiagnosticExplorer;
using DiagnosticExplorer.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace DiagnosticService.UnitTests.ClientHandlers;

/// <summary>
///     The per-process poll loop: error relay to browsers, the pause between polls, and the
///     suppression of a superseded loop's late answer (D17).
/// </summary>
public sealed class DiagnosticSubscriptionPollLoopTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AgentFault_IsRelayedToTheBrowser_AndPollingContinuesAfterThePause()
    {
        FakeTimeProvider clock = new();
        ScriptedClient agent = new();
        agent.Script(() => throw new InvalidOperationException("agent exploded"));
        agent.Script(() => new DiagnosticResponse { PropertyBags = [new PropertyBag("recovered")] });
        var browser = CreateBrowser();
        DiagnosticSubscription subscription = CreateSubscription(clock);

        subscription.SetDiagnosticClient(agent);
        await subscription.AddWebClient(browser.Handler);

        await browser.ErrorSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        browser.Errors.Should().ContainSingle().Which.Should().Be("agent exploded");
        agent.Calls.Should().Be(1, "the loop waits out the poll interval before asking again");

        clock.Advance(TimeSpan.FromSeconds(2));
        await browser.DiagnosticsSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        browser.Diagnostics.Single().PropertyBags.Single().Name.Should().Be("recovered");
        subscription.RemoveWebClient(browser.Handler);
    }

    [Fact]
    public async Task SupersededLoop_NeverPublishesItsLateAnswer()
    {
        FakeTimeProvider clock = new();
        BlockedClient stale = new();
        ScriptedClient replacement = new();
        replacement.Script(() => new DiagnosticResponse { PropertyBags = [new PropertyBag("fresh")] });
        var browser = CreateBrowser();
        DiagnosticSubscription subscription = CreateSubscription(clock);
        subscription.SetDiagnosticClient(stale);
        await subscription.AddWebClient(browser.Handler);
        await stale.Started.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        subscription.SetDiagnosticClient(replacement);
        await browser.DiagnosticsSeen.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        stale.Release(new DiagnosticResponse { PropertyBags = [new PropertyBag("stale")] });

        browser
            .Diagnostics.SelectMany(response => response.PropertyBags)
            .Select(bag => bag.Name)
            .Should()
            .Equal("fresh");
        subscription.RemoveWebClient(browser.Handler);
    }

    /// <summary>
    ///     An agent that fails to acknowledge the unsubscribe must not wedge the stream: once the
    ///     failure is observed the subscription can be started again (D18).
    /// </summary>
    [Fact]
    public async Task AFailedUnsubscribe_DoesNotPreventTheNextSubscribe()
    {
        EventClient agent = new() { FailUnsubscribe = true };
        var browser = CreateBrowser();
        DiagnosticSubscription subscription = CreateSubscription(new FakeTimeProvider());
        subscription.SetDiagnosticClient(agent);
        await subscription.AddWebClient(browser.Handler);
        await agent.Subscribed.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        subscription.RemoveWebClient(browser.Handler);
        await agent.UnsubscribeFailed.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await subscription.AddWebClient(browser.Handler);

        await agent.SecondSubscribe.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        agent
            .SecondSubscribe.Task.IsCompletedSuccessfully.Should()
            .BeTrue("the stream resubscribed after the failed unsubscribe");
        subscription.RemoveWebClient(browser.Handler);
    }

    private sealed class EventClient : ClientBase
    {
        private int _subscribes;

        public bool FailUnsubscribe { get; init; }
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondSubscribe { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UnsubscribeFailed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<DiagnosticResponse> GetDiagnostics(CancellationToken cancel) =>
            Task.Delay(Timeout.Infinite, cancel).ContinueWith<DiagnosticResponse>(_ => new(), cancel);

        public override Task SubscribeEvents()
        {
            if (Interlocked.Increment(ref _subscribes) == 1)
            {
                Subscribed.TrySetResult();
            }
            else
            {
                SecondSubscribe.TrySetResult();
            }

            return Task.CompletedTask;
        }

        public override Task UnsubscribeEvents()
        {
            if (!FailUnsubscribe)
            {
                return Task.CompletedTask;
            }

            UnsubscribeFailed.TrySetResult();
            return Task.FromException(new InvalidOperationException("agent did not acknowledge"));
        }
    }

    private static DiagnosticSubscription CreateSubscription(FakeTimeProvider clock) =>
        new(new DiagProcess { Id = "process-1", ProcessName = "Test Process" }, clock);

    private static Browser CreateBrowser()
    {
        Browser browser = new();
        var client = Substitute.For<IWebHubClient>();
        client
            .ShowDiagnostics(Arg.Any<string>(), Arg.Any<DiagnosticResponse>())
            .Returns(call =>
            {
                browser.Diagnostics.Add(call.ArgAt<DiagnosticResponse>(1));
                browser.DiagnosticsSeen.TrySetResult();
                return Task.CompletedTask;
            });
        client
            .ShowDiagnosticsError(Arg.Any<string>(), Arg.Any<string>())
            .Returns(call =>
            {
                browser.Errors.Add(call.ArgAt<string>(1));
                browser.ErrorSeen.TrySetResult();
                return Task.CompletedTask;
            });
        client.InitializeLogStream(Arg.Any<string>(), Arg.Any<LogStreamInitialization>()).Returns(Task.CompletedTask);
        client.SetProcesses(Arg.Any<DiagProcess[]>()).Returns(Task.CompletedTask);
        browser.Handler = new WebClientHandler("connection-1", client);
        return browser;
    }

    private sealed class Browser
    {
        public List<DiagnosticResponse> Diagnostics { get; } = [];
        public List<string> Errors { get; } = [];
        public TaskCompletionSource DiagnosticsSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ErrorSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WebClientHandler Handler { get; set; } = null!;
    }

    private abstract class ClientBase : IDiagnosticClient
    {
        public abstract Task<DiagnosticResponse> GetDiagnostics(CancellationToken cancel);

        public Task<DrillDownResponse> GetDrillDown(DrillDownRequest request) =>
            Task.FromResult(new DrillDownResponse());

        public Task<OperationResponse> SetProperty(
            string requestId,
            string[] objectPaths,
            string path,
            string? value
        ) => Task.FromResult(new OperationResponse());

        public Task<OperationResponse> ExecuteOperation(
            string requestId,
            string[] objectPaths,
            string path,
            string operation,
            string[] arguments
        ) => Task.FromResult(new OperationResponse());

        public virtual Task SubscribeEvents() => Task.CompletedTask;

        public virtual Task UnsubscribeEvents() => Task.CompletedTask;

        public IObservable<LogStreamInitialization> LogStreamInitialized { get; } =
            new Subject<LogStreamInitialization>();

        public IObservable<LogStreamEvent[]> LogStreamEvents { get; } = new Subject<LogStreamEvent[]>();
    }

    /// <summary>Answers each poll from a script; once exhausted it parks until cancelled.</summary>
    private sealed class ScriptedClient : ClientBase
    {
        private readonly Queue<Func<DiagnosticResponse>> _script = new();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Script(Func<DiagnosticResponse> step) => _script.Enqueue(step);

        public override Task<DiagnosticResponse> GetDiagnostics(CancellationToken cancel)
        {
            Interlocked.Increment(ref _calls);
            return _script.TryDequeue(out var step)
                ? Task.Run(step, cancel)
                : Task.Delay(Timeout.Infinite, cancel).ContinueWith<DiagnosticResponse>(_ => new(), cancel);
        }
    }

    /// <summary>An agent that answers a poll only when told to, and then ignores the token.</summary>
    /// <remarks>
    ///     The answer's task runs its continuations inline (no RunContinuationsAsynchronously), so
    ///     the loop has consumed the answer by the time <see cref="Release" /> returns and the test
    ///     can assert straight after it without waiting on anything.
    /// </remarks>
    private sealed class BlockedClient : ClientBase
    {
        private readonly TaskCompletionSource<DiagnosticResponse> _answer = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(DiagnosticResponse response) => _answer.TrySetResult(response);

        public override Task<DiagnosticResponse> GetDiagnostics(CancellationToken cancel)
        {
            Started.TrySetResult();
            return _answer.Task;
        }
    }
}
