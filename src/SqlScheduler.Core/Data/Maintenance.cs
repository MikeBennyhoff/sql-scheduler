using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SqlScheduler.Core.Data;

/// <summary>Configuration "Maintenance".</summary>
public sealed class MaintenanceOptions
{
    /// <summary>Run history older than this is deleted. 0 = no age limit.</summary>
    public int HistoryDays { get; set; } = 90;
    /// <summary>Only this many newest runs are kept per job. 0 = no count limit.</summary>
    public int HistoryRunsPerJob { get; set; } = 1000;
    /// <summary>Saved results of a deleted job are removed once they are this old.</summary>
    public int OrphanResultDays { get; set; } = 30;
    /// <summary>A warning is logged when a database reaches this size (SQL Express stops at 10 GB).</summary>
    public double WarnDatabaseGb { get; set; } = 7;
}

/// <summary>Hourly housekeeping by the service: trims run history, clears results of deleted jobs, warns before SQL Express is full.</summary>
public sealed class Maintenance(SchedulerDbOptions scheduler, ResultsDbOptions results, MaintenanceOptions options, ILogger<Maintenance> log)
{
    public async Task RunAsync(CancellationToken ct = default)
    {
        await using var db = new SqlConnection(scheduler.ConnectionString);
        await db.OpenAsync(ct);
        var removed = 0;
        int n;
        do
        {
            n = await db.ExecuteAsync(new CommandDefinition("""
                ;WITH ranked AS (
                    SELECT HistoryId, StartTime, Status, ROW_NUMBER() OVER (PARTITION BY JobId ORDER BY StartTime DESC, HistoryId DESC) AS rn
                    FROM dbo.JobHistory)
                DELETE TOP (5000) FROM ranked
                WHERE Status <> 2 AND ((@days > 0 AND StartTime < DATEADD(DAY, -@days, SYSUTCDATETIME())) OR (@runs > 0 AND rn > @runs));
                """, new { days = options.HistoryDays, runs = options.HistoryRunsPerJob }, commandTimeout: 300, cancellationToken: ct));
            removed += n;
        } while (n >= 5000);
        if (removed > 0) log.LogInformation("Removed {Count} old run history rows.", removed);

        await WarnIfBigAsync(db, ct);
        if (results.ConnectionString is not null) await CleanResultsAsync(db, ct);
    }

    private async Task CleanResultsAsync(SqlConnection schedulerDb, CancellationToken ct)
    {
        try
        {
            await using var db = new SqlConnection(results.ConnectionString);
            await db.OpenAsync(ct);
            await WarnIfBigAsync(db, ct);
            // Only jobs deleted on THIS install: a job that is merely unknown here (a rebuilt control database, a second install
            // saving into the same Results database) keeps its results.
            var deleted = (await schedulerDb.QueryAsync<(int JobId, string JobName)>(new CommandDefinition("""
                IF OBJECT_ID(N'dbo.DeletedJobs') IS NULL SELECT 0 AS JobId, N'' AS JobName WHERE 1 = 0
                ELSE SELECT d.JobId, d.JobName FROM dbo.DeletedJobs d WHERE NOT EXISTS (SELECT 1 FROM dbo.ScheduledJobs j WHERE j.JobId = d.JobId)
                """, cancellationToken: ct))).ToHashSet();
            var tables = await db.QueryAsync<(int JobId, string TableName, string JobName)>(new CommandDefinition("SELECT JobId, TableName, JobName FROM dbo.ResultTables", cancellationToken: ct));
            foreach (var (jobId, table, _) in tables.Where(t => deleted.Contains((t.JobId, t.JobName))).ToList())
            {
                var full = "results.[" + table.Replace("]", "]]") + "]";
                var left = await db.ExecuteScalarAsync<long>(new CommandDefinition($"""
                    IF OBJECT_ID(@full) IS NULL SELECT CAST(0 AS bigint)
                    ELSE
                    BEGIN
                        DELETE FROM {full} WHERE RunTimeUtc < DATEADD(DAY, -@days, SYSUTCDATETIME());
                        SELECT COUNT_BIG(*) FROM {full};
                    END
                    """, new { full, days = options.OrphanResultDays }, commandTimeout: 600, cancellationToken: ct));
                if (left > 0) continue;
                await db.ExecuteAsync(new CommandDefinition($"DROP TABLE IF EXISTS {full}; DELETE FROM dbo.ResultTables WHERE JobId = @jobId AND TableName = @table;",
                    new { jobId, table }, cancellationToken: ct));
                log.LogInformation("Removed the empty result table of deleted job {JobId}: {Table}.", jobId, table);
            }
        }
        catch (SqlException ex) when (ex.Number is 208 or 4060) { /* nothing has been saved yet */ }
    }

    private async Task WarnIfBigAsync(SqlConnection db, CancellationToken ct)
    {
        var gb = await db.ExecuteScalarAsync<double>(new CommandDefinition(
            "SELECT ISNULL(SUM(CAST(size AS float)), 0) * 8.0 / 1024 / 1024 FROM sys.database_files WHERE type = 0", cancellationToken: ct));
        if (gb >= options.WarnDatabaseGb)
            log.LogWarning("Database {Database} is {Size:0.0} GB. SQL Server Express stops at 10 GB.", db.Database, gb);
    }
}
