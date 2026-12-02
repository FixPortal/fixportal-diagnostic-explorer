using System.Collections.Concurrent;
using AwesomeAssertions;
using DiagnosticExplorer.Log4Net;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Filter;
using log4net.Repository;
using log4net.Repository.Hierarchy;
using NSubstitute;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     The small log4net integration pieces that decide whether an event is routed at all: the
///     "logger has no appender of its own" filter, the repository extension that installs the
///     routing appender, and the asynchronous forwarding wrapper (A13).
/// </summary>
[Collection(DiagnosticConfigurationCollection.Name)]
public sealed class Log4NetSupportTests
{
    [Fact]
    public void LoggerNotFoundFilter_AcceptsOnlyARootChildThatHasNoAppenderOfItsOwn()
    {
        var repository = NewHierarchy();
        try
        {
            repository.GetLogger("Bare");
            ((Logger)repository.GetLogger("Owned")).AddAppender(new CollectingAppender());
            LoggerNotFoundFilter filter = new();

            filter.Decide(EventFor(repository, "Bare")).Should().Be(FilterDecision.Accept);
            filter.Decide(EventFor(repository, "Owned")).Should().Be(FilterDecision.Deny);
            filter.Decide(EventFor(repository, "NeverCreated")).Should().Be(FilterDecision.Deny);
        }
        finally
        {
            repository.Shutdown();
        }
    }

    [Fact]
    public void LoggerNotFoundFilter_DeniesAnEventFromARepositoryThatIsNotAHierarchy()
    {
        var other = Substitute.For<ILoggerRepository>();
        LoggingEvent loggingEvent = new(typeof(Log4NetSupportTests), other, "Bare", Level.Info, "m", null);

        new LoggerNotFoundFilter().Decide(loggingEvent).Should().Be(FilterDecision.Deny);
    }

    [Fact]
    public void ConfigureDiagnosticExplorer_InstallsOneRoutingAppender_AndReplacesItOnASecondCall()
    {
        var repository = NewHierarchy();
        try
        {
            repository.ConfigureDiagnosticExplorer();
            IAppender first = repository.Root.Appenders.Single();
            repository.ConfigureDiagnosticExplorer();

            repository.Root.Appenders.Should().ContainSingle().Which.Should().BeOfType<RoutingDiagnosticAppender>();
            repository.Root.Appenders.Single().Should().NotBeSameAs(first);
            repository.Configured.Should().BeTrue();
        }
        finally
        {
            repository.Shutdown();
        }
    }

    [Fact]
    public void ConfigureDiagnosticExplorer_RejectsNullAndNonHierarchyRepositories()
    {
        Action nullRepository = () => ((ILoggerRepository)null!).ConfigureDiagnosticExplorer();
        Action nonHierarchy = () => Substitute.For<ILoggerRepository>().ConfigureDiagnosticExplorer();

        nullRepository.Should().Throw<ArgumentNullException>();
        nonHierarchy.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void AsyncForwardingAppender_DeliversEventsToItsWrappedAppender_AndFlushesOnClose()
    {
        CollectingAppender wrapped = new();
        AsyncForwardingAppender appender = new() { Name = "async-under-test" };
        appender.AddAppender(wrapped);
        appender.ActivateOptions();

        appender.DoAppend(TestLoggingEvents.NewEvent("one"));
        appender.DoAppend(TestLoggingEvents.NewEvent("two"));
        appender.Close();

        wrapped.Messages.Should().Equal("one", "two");
        appender.CurrentQueueSize.Should().NotBeNull();
    }

    [Fact]
    public void AsyncForwardingAppender_BeforeActivation_DropsEventsInsteadOfThrowing()
    {
        AsyncForwardingAppender appender = new() { Name = "async-inactive" };

        Action append = () => appender.DoAppend(TestLoggingEvents.NewEvent("early"));

        append.Should().NotThrow();
        appender.CurrentQueueSize.Should().BeNull();
    }

    private static Hierarchy NewHierarchy() =>
        (Hierarchy)LogManager.CreateRepository("log4net-support-" + Guid.NewGuid().ToString("N"));

    private static LoggingEvent EventFor(Hierarchy repository, string loggerName) =>
        new(typeof(Log4NetSupportTests), repository, loggerName, Level.Info, "m", null);

    private sealed class CollectingAppender : AppenderSkeleton
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public string[] Messages => [.. _messages];

        protected override void Append(LoggingEvent loggingEvent) =>
            _messages.Enqueue(loggingEvent.RenderedMessage ?? string.Empty);
    }
}
