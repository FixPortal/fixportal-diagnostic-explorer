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
        try
        {
            await Task.Delay(Timeout.Infinite, cancel).WaitAsync(delay, timeProvider, cancel);
        }
        catch (TimeoutException)
        {
            // The delay elapsing is the expected way out.
        }
    }
}
