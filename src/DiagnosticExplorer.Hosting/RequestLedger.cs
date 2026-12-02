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
    private readonly Func<long> _nowMs;

    public RequestLedger()
        : this(() => DeduplicatedRequest.Clock.ElapsedMilliseconds) { }

    /// <param name="nowMs">Milliseconds on a monotonic clock; injected so retention is testable without waiting.</param>
    public RequestLedger(Func<long> nowMs)
        : base(StringComparer.Ordinal)
    {
        _nowMs = nowMs;
    }

    public long NowMs => _nowMs();

    public void Prune()
    {
        long now = NowMs;
        foreach (
            KeyValuePair<string, DeduplicatedRequest> entry in this.Where(candidate => candidate.Value.IsPrunable(now))
        )
        {
            Remove(entry);
        }

        if (Count <= DeduplicatedRequest.MaxRetained)
        {
            return;
        }

        // A host driven hard enough to hold more than this many ids has already had every retry
        // window it was promised for the oldest of them.
        foreach (
            KeyValuePair<string, DeduplicatedRequest> entry in this.Where(candidate => candidate.Value.IsComplete)
                .OrderBy(candidate => candidate.Value.CreatedMs)
                .Take(Count - DeduplicatedRequest.MaxRetained)
                .ToList()
        )
        {
            Remove(entry);
        }
    }

    // Key AND value: a concurrent prune must not evict a fresh entry that was re-added under the same key.
    private void Remove(KeyValuePair<string, DeduplicatedRequest> entry) =>
        ((ICollection<KeyValuePair<string, DeduplicatedRequest>>)this).Remove(entry);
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

    /// <param name="start">Begins the action; handed this entry so it can stamp its own completion.</param>
    public DeduplicatedRequest(Func<DeduplicatedRequest, Task<OperationResponse>> start, long createdMs)
    {
        // Lazy with ExecutionAndPublication: a racing GetOrAdd may build two entries, but only the
        // published one is ever started.
        Work = new Lazy<Task<OperationResponse>>(() => start(this), LazyThreadSafetyMode.ExecutionAndPublication);
        CreatedMs = createdMs;
    }

    public Lazy<Task<OperationResponse>> Work { get; }
    public long CreatedMs { get; }

    public bool IsComplete => Work.IsValueCreated && Work.Value.IsCompleted;

    /// <summary>When the action finished on the ledger's clock; negative while it is still queued or running.</summary>
    private long _completedMs = -1;

    public void MarkCompleted(long nowMs) => Interlocked.Exchange(ref _completedMs, nowMs);

    // Never while the work is still queued or running, and aged from its COMPLETION: an action that
    // waited on the gate or ran for minutes must still be answerable for the full window after it
    // finishes, because the operator only learns the outcome then. Dropping it earlier would let a
    // retry start a second copy of the very thing the entry exists to prevent.
    public bool IsPrunable(long now)
    {
        long completed = Interlocked.Read(ref _completedMs);
        return IsComplete && completed >= 0 && now - completed > RetentionMs;
    }
}
