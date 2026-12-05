using SqlScheduler.Core.Data;

namespace SqlScheduler;

/// <summary>
/// Prepares the database AFTER Windows has been told the service started. Done before host.Run(), a slow SQL Server at boot
/// made Windows give up on the service after 30 seconds and never start it again. Linked into the web project too.
/// </summary>
internal sealed class DatabaseStartup(SchedulerDbOptions db, IResultSettingsRepository results, IJobOptionsRepository options,
    ILogger<DatabaseStartup> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            await StartupWait.UntilAsync(async token =>
                {
                    await SqlConnectionRepository.EnsureSchemaAsync(db);
                    await RunAsAccountRepository.EnsureSchemaAsync(db);
                    await results.EnsureSchemaAsync();     // idempotent: an upgraded install gets its tables with no separate migration
                    await options.EnsureSchemaAsync();
                },
                TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
                ex => log.LogWarning("The database is not ready, trying again: {Message}", ex.Message), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogCritical(ex, "The database could not be prepared. The service is stopping.");
            Environment.ExitCode = 1;   // with the service's failure flag set, Windows then restarts it
            throw;
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
