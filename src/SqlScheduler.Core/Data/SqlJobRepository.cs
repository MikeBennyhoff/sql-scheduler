using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public sealed class SqlJobRepository : IJobRepository
{
    private readonly SchedulerDbOptions _options;

    public SqlJobRepository(SchedulerDbOptions options) => _options = options;

    private SqlConnection Open() => new(_options.ConnectionString);

    public async Task<IReadOnlyList<ScheduledJob>> GetDueJobsAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        const string sql = """
            SELECT JobId, Name, Enabled, ScheduleType, ScheduleExpr, JobType, Command, Arguments,
                   WorkingDirectory, InterpreterPath, ConnectionId, TimeoutSeconds, OverlapPolicy,
                   IsRunning, LastRunStart, LastRunEnd, NextRunTime, LastStatus
            FROM dbo.ScheduledJobs
            WHERE Enabled = 1 AND (NextRunTime IS NULL OR NextRunTime <= @now)
            """;
        using var conn = Open();
        var rows = await conn.QueryAsync<JobRow>(new CommandDefinition(sql, new { now = nowUtc }, cancellationToken: ct));
        return rows.Select(JobRow.ToModel).ToList();
    }

    public async Task<IReadOnlyList<ScheduledJob>> ListAllAsync(CancellationToken ct = default)
    {
        const string sql = """
            SELECT JobId, Name, Enabled, ScheduleType, ScheduleExpr, JobType, Command, Arguments,
                   WorkingDirectory, InterpreterPath, ConnectionId, TimeoutSeconds, OverlapPolicy,
                   IsRunning, LastRunStart, LastRunEnd, NextRunTime, LastStatus
            FROM dbo.ScheduledJobs
            ORDER BY Name
            """;
        using var conn = Open();
        var rows = await conn.QueryAsync<JobRow>(new CommandDefinition(sql, cancellationToken: ct));
        return rows.Select(JobRow.ToModel).ToList();
    }

    public async Task<int> SaveAsync(ScheduledJob job, CancellationToken ct = default)
    {
        using var conn = Open();
        if (job.JobId == 0)
        {
            const string insert = """
                INSERT INTO dbo.ScheduledJobs
                    (Name, Enabled, ScheduleType, ScheduleExpr, JobType, Command, Arguments,
                     WorkingDirectory, InterpreterPath, ConnectionId, TimeoutSeconds, OverlapPolicy, NextRunTime)
                OUTPUT INSERTED.JobId
                VALUES
                    (@Name, @Enabled, @ScheduleType, @ScheduleExpr, @JobType, @Command, @Arguments,
                     @WorkingDirectory, @InterpreterPath, @ConnectionId, @TimeoutSeconds, @OverlapPolicy, @NextRunTime)
                """;
            return await conn.ExecuteScalarAsync<int>(new CommandDefinition(insert, JobRow.FromModel(job), cancellationToken: ct));
        }

        const string update = """
            UPDATE dbo.ScheduledJobs SET
                Name = @Name, Enabled = @Enabled, ScheduleType = @ScheduleType, ScheduleExpr = @ScheduleExpr,
                JobType = @JobType, Command = @Command, Arguments = @Arguments, WorkingDirectory = @WorkingDirectory,
                InterpreterPath = @InterpreterPath, ConnectionId = @ConnectionId, TimeoutSeconds = @TimeoutSeconds,
                OverlapPolicy = @OverlapPolicy
            WHERE JobId = @JobId
            """;
        await conn.ExecuteAsync(new CommandDefinition(update, JobRow.FromModel(job), cancellationToken: ct));
        return job.JobId;
    }

    public async Task SetEnabledAsync(int jobId, bool enabled, CancellationToken ct = default)
    {
        const string sql = "UPDATE dbo.ScheduledJobs SET Enabled = @enabled WHERE JobId = @jobId";
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition(sql, new { jobId, enabled }, cancellationToken: ct));
    }

    public async Task RunNowAsync(int jobId, CancellationToken ct = default)
    {
        const string sql = "UPDATE dbo.ScheduledJobs SET NextRunTime = SYSUTCDATETIME() WHERE JobId = @jobId AND IsRunning = 0";
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition(sql, new { jobId }, cancellationToken: ct));
    }

    public async Task<JobDeleteResult> DeleteAsync(int jobId, CancellationToken ct = default)
    {
        // One transaction; the UPDLOCK/HOLDLOCK read makes "is it running?" and the delete atomic against the dispatcher
        // claiming the job at the same moment (TryClaimAsync updates IsRunning and would block on this lock).
        const string sql = """
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @running bit = (SELECT IsRunning FROM dbo.ScheduledJobs WITH (UPDLOCK, HOLDLOCK) WHERE JobId = @jobId);
            IF @running IS NULL
                SELECT 1;                                   -- not found
            ELSE IF @running = 1
                SELECT 2;                                   -- running now
            ELSE
            BEGIN
                DELETE FROM dbo.JobHistory WHERE JobId = @jobId;
                IF OBJECT_ID(N'dbo.JobResultSettings') IS NOT NULL DELETE FROM dbo.JobResultSettings WHERE JobId = @jobId;
                IF OBJECT_ID(N'dbo.JobOptions') IS NOT NULL DELETE FROM dbo.JobOptions WHERE JobId = @jobId;
                IF OBJECT_ID(N'dbo.DeletedJobs') IS NOT NULL
                    INSERT INTO dbo.DeletedJobs (JobId, JobName, DeletedUtc) SELECT JobId, Name, SYSUTCDATETIME() FROM dbo.ScheduledJobs WHERE JobId = @jobId;
                DELETE FROM dbo.ScheduledJobs WHERE JobId = @jobId;
                SELECT 0;                                   -- deleted
            END
            COMMIT;
            """;
        using var conn = Open();
        var code = await conn.QuerySingleAsync<int>(new CommandDefinition(sql, new { jobId }, cancellationToken: ct));
        return code switch { 0 => JobDeleteResult.Deleted, 2 => JobDeleteResult.Running, _ => JobDeleteResult.NotFound };
    }

    public async Task<bool> TryClaimAsync(int jobId, DateTime startUtc, bool allowWhileRunning = false, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE dbo.ScheduledJobs
            SET IsRunning = 1, LastRunStart = @startUtc
            OUTPUT INSERTED.JobId
            WHERE JobId = @jobId AND (IsRunning = 0 OR @allowWhileRunning = 1)
            """;
        using var conn = Open();
        var claimed = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(sql, new { jobId, startUtc, allowWhileRunning }, cancellationToken: ct));
        return claimed is not null;
    }

    public async Task RecoverInterruptedAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE dbo.JobHistory
            SET EndTime = @nowUtc, Status = 1,
                ErrorMessage = N'Interrupted: the scheduler service stopped or restarted while this job was running.'
            WHERE Status = 2;
            UPDATE dbo.ScheduledJobs SET IsRunning = 0 WHERE IsRunning = 1;
            """;
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition(sql, new { nowUtc }, cancellationToken: ct));
    }

    public async Task SetNextRunAsync(int jobId, DateTime nextRunUtc, CancellationToken ct = default)
    {
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition("UPDATE dbo.ScheduledJobs SET NextRunTime = @nextRunUtc WHERE JobId = @jobId",
            new { jobId, nextRunUtc }, cancellationToken: ct));
    }

    public async Task ReleaseAsync(int jobId, DateTime endUtc, JobStatus status, DateTime nextRunUtc, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE dbo.ScheduledJobs
            SET IsRunning = 0, LastRunEnd = @endUtc, LastStatus = @status, NextRunTime = @nextRunUtc
            WHERE JobId = @jobId
            """;
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition(sql, new { jobId, endUtc, status = (byte)status, nextRunUtc }, cancellationToken: ct));
    }

    public async Task<long> AppendHistoryAsync(JobHistoryEntry entry, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO dbo.JobHistory (JobId, StartTime, Status)
            OUTPUT INSERTED.HistoryId
            VALUES (@JobId, @StartTime, @Status)
            """;
        using var conn = Open();
        return await conn.ExecuteScalarAsync<long>(new CommandDefinition(sql,
            new { entry.JobId, entry.StartTime, Status = (byte)entry.Status }, cancellationToken: ct));
    }

    public async Task CompleteHistoryAsync(long historyId, DateTime endUtc, JobStatus status, int? exitCode, string? output, string? error, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE dbo.JobHistory
            SET EndTime = @endUtc, Status = @status, ExitCode = @exitCode, Output = @output, ErrorMessage = @error
            WHERE HistoryId = @historyId
            """;
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition(sql,
            new { historyId, endUtc, status = (byte)status, exitCode, output, error }, cancellationToken: ct));
    }

    /// <summary>Dapper-mapping shape (raw TINYINT columns) — kept private so the public model stays enum-typed.</summary>
    private sealed class JobRow
    {
        public int JobId { get; set; }
        public string Name { get; set; } = "";
        public bool Enabled { get; set; }
        public byte ScheduleType { get; set; }
        public string ScheduleExpr { get; set; } = "";
        public byte JobType { get; set; }
        public string Command { get; set; } = "";
        public string? Arguments { get; set; }
        public string? WorkingDirectory { get; set; }
        public string? InterpreterPath { get; set; }
        public int? ConnectionId { get; set; }
        public int TimeoutSeconds { get; set; }
        public byte OverlapPolicy { get; set; }
        public bool IsRunning { get; set; }
        public DateTime? LastRunStart { get; set; }
        public DateTime? LastRunEnd { get; set; }
        public DateTime? NextRunTime { get; set; }
        public byte? LastStatus { get; set; }

        public static ScheduledJob ToModel(JobRow r) => new()
        {
            JobId = r.JobId,
            Name = r.Name,
            Enabled = r.Enabled,
            ScheduleType = (ScheduleType)r.ScheduleType,
            ScheduleExpr = r.ScheduleExpr,
            JobType = (JobType)r.JobType,
            Command = r.Command,
            Arguments = r.Arguments,
            WorkingDirectory = r.WorkingDirectory,
            InterpreterPath = r.InterpreterPath,
            ConnectionId = r.ConnectionId,
            TimeoutSeconds = r.TimeoutSeconds,
            OverlapPolicy = (OverlapPolicy)r.OverlapPolicy,
            IsRunning = r.IsRunning,
            LastRunStart = r.LastRunStart,
            LastRunEnd = r.LastRunEnd,
            NextRunTime = r.NextRunTime,
            LastStatus = r.LastStatus is null ? null : (JobStatus)r.LastStatus
        };

        public static object FromModel(ScheduledJob j) => new
        {
            j.JobId,
            j.Name,
            j.Enabled,
            ScheduleType = (byte)j.ScheduleType,
            j.ScheduleExpr,
            JobType = (byte)j.JobType,
            j.Command,
            j.Arguments,
            j.WorkingDirectory,
            j.InterpreterPath,
            j.ConnectionId,
            j.TimeoutSeconds,
            OverlapPolicy = (byte)j.OverlapPolicy,
            j.NextRunTime
        };
    }
}
