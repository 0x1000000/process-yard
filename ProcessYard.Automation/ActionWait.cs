using System.Diagnostics;

namespace ProcessYard.Automation;

internal static class ActionWait
{
    private static readonly TimeSpan TimerSlice = TimeSpan.FromDays(30);

    internal static async Task<T> WaitAsync<T>(Task<T> operation, long seconds, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(seconds);
        var started = Stopwatch.GetTimestamp();
        var remaining = timeout;
        while (remaining > TimerSlice)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(TimerSlice, cancellation.Token);
            if (await Task.WhenAny(operation, delay) == operation)
            {
                await cancellation.CancelAsync();
                return await operation;
            }

            cancellationToken.ThrowIfCancellationRequested();
            remaining = timeout - Stopwatch.GetElapsedTime(started);
        }

        return await operation.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, cancellationToken);
    }
}