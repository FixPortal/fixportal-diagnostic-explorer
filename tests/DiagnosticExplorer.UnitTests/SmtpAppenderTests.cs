using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using DiagnosticExplorer.Log4Net;
using log4net.Core;
using log4net.Layout;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     Host parsing, failover order and subject fallbacks of <see cref="SmtpAppender" />, driven
///     against a loopback listener that speaks just enough SMTP to accept one message (A12).
///     The TLS-with-Basic clause lives in a private method that builds its own SmtpClient and is
///     not observable from here.
/// </summary>
[Collection(DiagnosticConfigurationCollection.Name)]
public sealed class SmtpAppenderTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly List<SmtpAppender> _appenders = [];

    public void Dispose()
    {
        foreach (SmtpAppender appender in _appenders)
        {
            appender.Close();
        }
    }

    [Fact]
    public void ActivateOptions_SplitsTheHostListOnCommasAndSemicolons_AndMapsDefaultToTheDefaultHost()
    {
        SmtpAppender appender = Create("hosts-1", "mail-a.example; mail-b.example , Default,,");

        appender
            .Proxies.Select(proxy => proxy.SmtpHost)
            .Should()
            .Equal("mail-a.example", "mail-b.example", SmtpAppender.DefaultHostName);
    }

    [Fact]
    public void ActivateOptions_WithNoHosts_UsesTheDefaultHost()
    {
        SmtpAppender appender = Create("hosts-2", "  ");

        appender.Proxies.Select(proxy => proxy.SmtpHost).Should().Equal(SmtpAppender.DefaultHostName);
    }

    [Theory]
    [InlineData("one.example", 0)]
    [InlineData("one.example,two.example", 5)]
    public void ActivateOptions_DefaultsTheQuarantineToZeroForOneHostAndFiveMinutesForSeveral(string hosts, int minutes)
    {
        SmtpAppender appender = Create("failtimeout-" + minutes, hosts);

        appender.FailTimeout.Should().Be(TimeSpan.FromMinutes(minutes));
    }

    [Fact]
    public async Task AFailingFirstHost_FailsOverToTheNextHost_AndCountsBoth()
    {
        await using StubSmtpServer server = new();
        // 127.0.0.2 shares the loopback range but nothing listens there, so the first host refuses.
        SmtpAppender appender = Create("failover-1", "127.0.0.2,127.0.0.1", server.Port);

        appender.DoAppend(TestLoggingEvents.NewEvent("the-body"));

        string data = await server.Message.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        data.Should().Contain("the-body");
        appender.EventsErrored.Total.Should().Be(1UL, "only the refusing first host failed");
        appender.EventsOut.Total.Should().Be(1UL);
    }

    [Fact]
    public async Task AHealthyFirstHost_StarvesTheSecond()
    {
        await using StubSmtpServer server = new();
        SmtpAppender appender = Create("failover-2", "127.0.0.1,127.0.0.2", server.Port);

        appender.DoAppend(TestLoggingEvents.NewEvent("only-once"));

        await server.Message.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        appender.EventsErrored.Total.Should().Be(0UL);
        appender.EventsOut.Total.Should().Be(1UL);
    }

    [Fact]
    public async Task WithoutASubjectLayout_TheSubjectIsNoSubject()
    {
        await using StubSmtpServer server = new();
        SmtpAppender appender = Create("subject-1", "127.0.0.1", server.Port);

        appender.DoAppend(TestLoggingEvents.NewEvent("body"));

        (await server.Message.Task.WaitAsync(Bound, TestContext.Current.CancellationToken))
            .Should()
            .Contain("Subject: No Subject");
    }

    [Fact]
    public async Task ASubjectLayoutThatThrows_IsReportedInTheSubjectInsteadOfLosingTheMail()
    {
        await using StubSmtpServer server = new();
        SmtpAppender appender = Create("subject-2", "127.0.0.1", server.Port, subject: new ThrowingLayout());

        appender.DoAppend(TestLoggingEvents.NewEvent("body"));

        (await server.Message.Task.WaitAsync(Bound, TestContext.Current.CancellationToken))
            .Should()
            .Contain("Subject: Bad subject format: layout exploded");
    }

    private SmtpAppender Create(string name, string hosts, int port = 0, ILayout? subject = null)
    {
        PatternLayout layout = new("%message%newline");
        layout.ActivateOptions();
        SmtpAppender appender = new()
        {
            Name = name,
            SmtpHost = hosts,
            Port = port,
            From = "agent@example.test",
            To = "ops@example.test",
            Layout = layout,
            Subject = subject!,
        };
        appender.ActivateOptions();
        _appenders.Add(appender);
        return appender;
    }

    private sealed class ThrowingLayout : LayoutSkeleton
    {
        public override void ActivateOptions()
        {
            // Nothing to configure: this layout exists only to throw.
        }

        public override void Format(TextWriter writer, LoggingEvent loggingEvent) =>
            throw new InvalidOperationException("layout exploded");
    }

    /// <summary>A loopback SMTP listener that accepts one message and records its DATA section.</summary>
    private sealed class StubSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public StubSmtpServer()
        {
            _listener.Start();
            _loop = Task.Run(() => Accept(_stop.Token), CancellationToken.None);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public TaskCompletionSource<string> Message { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task Accept(CancellationToken cancel)
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(cancel);
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new(stream, Encoding.ASCII);
                await using StreamWriter writer = new(stream, Encoding.ASCII);
                writer.NewLine = "\r\n";
                writer.AutoFlush = true;
                await writer.WriteLineAsync("220 stub ready");
                StringBuilder data = new();
                bool inData = false;
                while (await reader.ReadLineAsync(cancel) is { } line)
                {
                    if (inData)
                    {
                        if (line == ".")
                        {
                            inData = false;
                            Message.TrySetResult(data.ToString());
                            await writer.WriteLineAsync("250 accepted");
                            continue;
                        }

                        data.AppendLine(line);
                        continue;
                    }

                    if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                    {
                        inData = true;
                        await writer.WriteLineAsync("354 send it");
                    }
                    else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("221 bye");
                        break;
                    }
                    else
                    {
                        await writer.WriteLineAsync("250 ok");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Disposed before a client connected.
            }
            catch (IOException)
            {
                // The client hung up.
            }
            catch (SocketException)
            {
                // The listener was stopped under the accept.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }
}
