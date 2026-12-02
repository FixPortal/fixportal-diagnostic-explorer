using AwesomeAssertions;
using DiagnosticExplorer.Logging;
using Microsoft.Extensions.Logging;

namespace DiagnosticExplorer.UnitTests.Logging;

/// <summary>A rejected <c>Configure</c> must leave the store exactly as it was (C9).</summary>
public sealed class LogEventStoreConfigureTests
{
    [Fact]
    public void ARejectedConfigure_LeavesRetentionEventsAndLiveSubscribersIntact()
    {
        var store = new LogEventStore(new LogEventRetentionOptions().WithMaxEvents(3));
        store.Publish(new EventSinkLogEvent("App", LogLevel.Information, "kept"));
        using var subscription = store.CreateSubscription();

        Action reject = () =>
            store.Configure(new LogEventRetentionOptions().WithMaxEvents(0), new LogStreamRoutingConfiguration());

        reject.Should().Throw<InvalidOperationException>();
        var initialization = store.CreateInitialization();
        initialization.MaxEvents.Should().Be(3);
        initialization.ReplayEvents.Select(e => e.Message).Should().Equal("kept");
        subscription
            .Events.Completion.IsCompleted.Should()
            .BeFalse("a rejected Configure must not supersede subscribers");
    }
}
