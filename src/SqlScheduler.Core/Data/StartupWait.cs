namespace SqlScheduler.Core.Data;

/// <summary>Repeats start-up database work until it succeeds. After a reboot SQL Server is often not ready when the services start.</summary>
public static class StartupWait
{
    public static async Task UntilAsync(Func<CancellationToken, Task> work, TimeSpan limit, TimeSpan delay,
        Action<Exception>? onRetry = null, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + limit;
        while (true)
        {
            try
            {
                await work(ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && DateTime.UtcNow < until)
            {
                onRetry?.Invoke(ex);
                await Task.Delay(delay, ct);
            }
        }
    }
}
