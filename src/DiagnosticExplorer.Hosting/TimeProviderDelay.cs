namespace DiagnosticExplorer;

/// <summary>
///     Waits on an injected clock. <c>Task.Delay(TimeSpan, TimeProvider, CancellationToken)</c> does
///     not exist on net48, which this assembly also targets, so the delay is built from
///     <c>Task.WaitAsync</c>, which the TimeProvider package supplies there.
/// </summary>
internal static class TimeProviderDelay
{
    public static async Task Delay(TimeProvider timeProvider, TimeSpan delay, CancellationToken cancel)
    {
        // A token of its own, cancelled on the way out: the inner delay would otherwise stay
        // registered on a long-lived token (the handler's stop token) after every completed wait.
        using var inner = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task pending = Task.Delay(Timeout.Infinite, inner.Token);
        try
        {
            await pending.WaitAsync(delay, timeProvider, cancel);
        }
        catch (TimeoutException)
        {
            // The delay elapsing is the expected way out.
        }
        finally
        {
            await CancelQuietly(inner);
        }
    }

    private static async Task CancelQuietly(CancellationTokenSource source)
    {
#if NET48
        source.Cancel();
        await Task.CompletedTask;
#else
        await source.CancelAsync();
#endif
    }
}
