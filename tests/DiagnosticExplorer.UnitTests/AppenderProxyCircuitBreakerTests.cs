using AwesomeAssertions;
using DiagnosticExplorer.Log4Net;
using Microsoft.Extensions.Time.Testing;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     The closed/open/half-open circuit breaker in <see cref="AppenderProxyBase.DoAppend" />
///     is the failure-isolation layer that keeps a broken log target from being hammered by
///     the host app. These tests pin the state transitions deterministically via the
///     injected clock — no sleeps or shared mutable state. (DE-11, DEX-05)
/// </summary>
public sealed class AppenderProxyCircuitBreakerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero));
    private readonly TestProxy _proxy;

    public AppenderProxyCircuitBreakerTests() => _proxy = new TestProxy(Timeout, _timeProvider);

    /// <summary>
    ///     A failed append opens the breaker; while open, calls are rejected without the
    ///     wrapped append action being invoked at all.
    /// </summary>
    [Fact]
    public void DoAppend_AfterFailure_OpensBreakerAndRejectsWithoutCallingAction()
    {
        var attempts = new List<byte>();
        AppendResult Failing()
        {
            attempts.Add(0);
            return new AppendResult(false, "target is down");
        }

        _proxy.TryAppend(Failing).Should().BeFalse();
        _proxy.IsInError.Should().BeTrue();

        attempts.Clear();
        _proxy.TryAppend(Failing).Should().BeFalse();
        _proxy.TryAppend(Failing).Should().BeFalse();

        attempts.Should().BeEmpty();
    }

    /// <summary>
    ///     Once the quarantine timeout has elapsed, the next call becomes the half-open
    ///     probe and runs the action; a successful probe closes the breaker and normal
    ///     appends flow again.
    /// </summary>
    [Fact]
    public void DoAppend_AfterCooldown_ProbesOnceAndClosesOnSuccess()
    {
        _proxy.TryAppend(() => new AppendResult(false, "target is down")).Should().BeFalse();

        // Still inside the quarantine window: rejected without probing.
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        var probeCalls = 0;
        AppendResult Probe()
        {
            probeCalls++;
            return new AppendResult(true);
        }

        _proxy.TryAppend(Probe).Should().BeFalse();
        probeCalls.Should().Be(0);

        // Past the cooldown: this call is the probe and runs the action.
        _timeProvider.Advance(Timeout - TimeSpan.FromMinutes(1));
        _proxy.TryAppend(Probe).Should().BeTrue();
        probeCalls.Should().Be(1);
        _proxy.IsInError.Should().BeFalse();

        // Probe succeeded, breaker closed: subsequent appends go straight through.
        _proxy.TryAppend(Probe).Should().BeTrue();
        probeCalls.Should().Be(2);
    }

    /// <summary>
    ///     DoAppend releases the state lock while the probing action runs, so a reentrant
    ///     TryAppend issued from inside the probe observes exactly what a second thread
    ///     would (half-open) and must be rejected without invoking the wrapped action —
    ///     at most one probe in flight.
    /// </summary>
    [Fact]
    public void DoAppend_WhileHalfOpenProbeInFlight_RejectsReentrantAppend()
    {
        _proxy.TryAppend(() => new AppendResult(false, "target is down")).Should().BeFalse();
        _timeProvider.Advance(Timeout + TimeSpan.FromSeconds(1));

        bool? reentrantResult = null;
        var reentrantCalls = 0;

        AppendResult Probe()
        {
            reentrantResult = _proxy.TryAppend(() =>
            {
                reentrantCalls++;
                return new AppendResult(true);
            });
            return new AppendResult(true);
        }

        _proxy.TryAppend(Probe).Should().BeTrue();

        reentrantResult.Should().BeFalse();
        reentrantCalls.Should().Be(0);
    }

    /// <summary>
    ///     A probe that fails closes nothing: the breaker reopens with a fresh quarantine measured
    ///     from the probe, not from the original failure (D21).
    /// </summary>
    [Fact]
    public void DoAppend_WhenTheProbeFails_ReopensWithAFreshTimeout()
    {
        _proxy.TryAppend(() => new AppendResult(false, "target is down")).Should().BeFalse();
        _timeProvider.Advance(Timeout);
        _proxy.TryAppend(() => new AppendResult(false, "still down")).Should().BeFalse("the probe ran and failed");
        _proxy.IsInError.Should().BeTrue();

        var calls = 0;
        AppendResult Counted()
        {
            calls++;
            return new AppendResult(true);
        }

        _timeProvider.Advance(Timeout - TimeSpan.FromSeconds(1));
        _proxy.TryAppend(Counted).Should().BeFalse("the new quarantine started at the failed probe");
        calls.Should().Be(0);

        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        _proxy.TryAppend(Counted).Should().BeTrue();
        calls.Should().Be(1);
    }

    /// <summary>A zero timeout means never quarantine: every call reaches the target (D21).</summary>
    [Fact]
    public void DoAppend_WithAZeroTimeout_NeverOpensTheBreaker()
    {
        var proxy = new TestProxy(TimeSpan.Zero, _timeProvider);
        var calls = 0;
        AppendResult Failing()
        {
            calls++;
            return new AppendResult(false, "down");
        }

        proxy.TryAppend(Failing).Should().BeFalse();
        proxy.TryAppend(Failing).Should().BeFalse();

        calls.Should().Be(2);
        proxy.IsInError.Should().BeFalse();
    }

    /// <summary>
    ///     Minimal concrete proxy exposing the protected DoAppend: the breaker itself is
    ///     entirely real, only the abstract shell is filled in.
    /// </summary>
    private sealed class TestProxy : AppenderProxyBase
    {
        public TestProxy(TimeSpan timeout, TimeProvider timeProvider)
            : base(timeout, timeProvider) { }

        public bool TryAppend(Func<AppendResult> action) => DoAppend(action);
    }
}
