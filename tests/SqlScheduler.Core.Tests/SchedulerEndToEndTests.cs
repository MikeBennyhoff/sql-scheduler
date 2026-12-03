using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Scheduling;
using Xunit;

namespace SqlScheduler.Core.Tests;

/// <summary>
/// Real repository + dispatcher + executor against a real (scratch) control database, running real Python.
/// Only runs when SQLSCHED_TEST_CONN points at a database that already has db\001-schema.sql applied;
/// otherwise it passes vacuously. NEVER point it at a production scheduler database - it deletes jobs.
/// </summary>
public class SchedulerEndToEndTests
{
    private static readonly string? Conn = Environment.GetEnvironmentVariable("SQLSCHED_TEST_CONN");
    private static readonly string Python = @"C:\SqlSchedulerTests\.venv\Scripts\python.exe";

    private static async Task Reset()
    {
        await using var c = new SqlConnection(Conn);
        await c.ExecuteAsync("DELETE FROM dbo.JobHistory; DELETE FROM dbo.ScheduledJobs;");
    }

    private static (JobDispatcher d, SqlJobRepository repo) Build()
    {
        var repo = new SqlJobRepository(new SchedulerDbOptions { ConnectionString = Conn! });
        var d = new JobDispatcher(repo, new IJobExecutor[] { new ProcessJobExecutor() }, NullLogger<JobDispatcher>.Instance);
        return (d, repo);
    }

    [Fact]
    public async Task PythonJob_RunsThroughTheDatabaseAndWritesHistory()
    {
        if (Conn is null || !File.Exists(Python)) return;
        await Reset();
        var dir = Path.Combine(Path.GetTempPath(), "sqlsched-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "load job.py");
        File.WriteAllText(script, "import sys, os\nprint('e2e ok caf\\u00e9', sys.argv[1:], os.getcwd())");

        var (d, repo) = Build();
        var id = await repo.SaveAsync(new ScheduledJob
        {
            Name = "e2e-python", ScheduleType = ScheduleType.Interval, ScheduleExpr = "3600", JobType = JobType.Python,
            Command = script, Arguments = "--x 1", InterpreterPath = Python, TimeoutSeconds = 30,
            NextRunTime = DateTime.UtcNow.AddMinutes(-1)
        });

        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(30));

        var job = (await repo.ListAllAsync()).Single(j => j.JobId == id);
        Assert.False(job.IsRunning);
        Assert.Equal(JobStatus.Success, job.LastStatus);
        Assert.True(job.NextRunTime > DateTime.UtcNow.AddMinutes(50), "next run should be about an hour out");

        await using var c = new SqlConnection(Conn);
        var h = await c.QuerySingleAsync<(byte Status, int? ExitCode, string Output)>(
            "SELECT Status, ExitCode, Output FROM dbo.JobHistory WHERE JobId = @id", new { id });
        Assert.Equal((byte)JobStatus.Success, h.Status);
        Assert.Equal(0, h.ExitCode);
        Assert.Contains("e2e ok caf\u00e9 ['--x', '1']", h.Output);
        Assert.Contains(dir, h.Output, StringComparison.OrdinalIgnoreCase);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Recovery_ClearsAJobLeftRunningByACrash_AndItRunsAgain()
    {
        if (Conn is null || !File.Exists(Python)) return;
        await Reset();
        var (d, repo) = Build();
        var id = await repo.SaveAsync(new ScheduledJob
        {
            Name = "e2e-stuck", ScheduleType = ScheduleType.Interval, ScheduleExpr = "3600", JobType = JobType.Cmd,
            Command = "echo recovered", TimeoutSeconds = 30, NextRunTime = DateTime.UtcNow.AddMinutes(-1)
        });
        await using (var c = new SqlConnection(Conn))
        {
            await c.ExecuteAsync("UPDATE dbo.ScheduledJobs SET IsRunning = 1 WHERE JobId = @id; " +
                                 "INSERT dbo.JobHistory (JobId, StartTime, Status) VALUES (@id, SYSUTCDATETIME(), 2)", new { id });
        }

        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(10));
        Assert.True((await repo.ListAllAsync()).Single().IsRunning, "without recovery the job is stuck");

        await d.RecoverAsync(DateTime.UtcNow);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(30));

        var job = (await repo.ListAllAsync()).Single();
        Assert.False(job.IsRunning);
        Assert.Equal(JobStatus.Success, job.LastStatus);
        await using var c2 = new SqlConnection(Conn);
        var statuses = (await c2.QueryAsync<byte>("SELECT Status FROM dbo.JobHistory ORDER BY HistoryId")).ToList();
        Assert.Equal(new byte[] { (byte)JobStatus.Failed, (byte)JobStatus.Success }, statuses);
    }

    [Fact]
    public async Task RunAnyway_ClaimSucceedsWhileRunning_ButSkipClaimDoesNot()
    {
        if (Conn is null) return;
        await Reset();
        var repo = new SqlJobRepository(new SchedulerDbOptions { ConnectionString = Conn });
        var id = await repo.SaveAsync(new ScheduledJob
        {
            Name = "e2e-claim", ScheduleType = ScheduleType.Interval, ScheduleExpr = "60", JobType = JobType.Cmd,
            Command = "echo", TimeoutSeconds = 30, NextRunTime = DateTime.UtcNow
        });
        Assert.True(await repo.TryClaimAsync(id, DateTime.UtcNow));
        Assert.False(await repo.TryClaimAsync(id, DateTime.UtcNow));
        Assert.True(await repo.TryClaimAsync(id, DateTime.UtcNow, allowWhileRunning: true));
    }
}
