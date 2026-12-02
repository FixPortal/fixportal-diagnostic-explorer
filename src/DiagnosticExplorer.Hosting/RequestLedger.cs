using System.Collections.Concurrent;
using System.Diagnostics;

namespace DiagnosticExplorer;

/// <summary>
///     Completed and in-flight operator actions, keyed by the request that asked for them. Owned by
///     whatever outlives a connection (RegistrationHandler), not by the adapter, because a retry
///     after a reconnect lands on a NEW adapter and must still find the first run.
/// </summary>
internal sealed class RequestLedger : ConcurrentDictionary<string, DeduplicatedRequest>
{
    public RequestLedger()
        : base(StringComparer.Ordinal) { }
}

internal sealed class DeduplicatedRequest
{
    /// <summary>How long a completed action stays answerable to a repeat of its request id.</summary>
    /// <remarks>
    ///     Longer than the service's operation timeout, because the retry this guards against is
    ///     the one that timeout provokes. See DiagnosticClientHandler.DefaultOperationTimeout.
    /// </remarks>
    public const int RetentionMs = 5 * 60 * 1000;

    /// <summary>A ceiling on retained request ids, so a long-lived agent cannot grow one per action forever.</summary>
    public const int MaxRetained = 512;

    /// <summary>Ages request ids. A stopwatch rather than the wall clock, so a clock adjustment
    /// cannot make a retained entry look older or younger than it is.</summary>
    public static readonly Stopwatch Clock = Stopwatch.StartNew();

    public DeduplicatedRequest(Lazy<Task<OperationResponse>> work, long createdMs)
    {
        Work = work;
        CreatedMs = createdMs;
    }

    public Lazy<Task<OperationResponse>> Work { get; }
    public long CreatedMs { get; }

    public bool IsComplete => Work.IsValueCreated && Work.Value.IsCompleted;

    // Never while the work is still running: dropping it there would let a retry start a
    // second copy of the very thing the entry exists to prevent.
    public bool IsPrunable(long now) => IsComplete && now - CreatedMs > RetentionMs;
}
