using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Scheduling;
using Xunit;

namespace SqlScheduler.Core.Tests;

public class SqlBatchSplitterTests
{
    [Fact]
    public void SplitsOnGoLines_AndKeepsTheRest()
    {
        var b = SqlBatchSplitter.Split("SELECT 1\nGO\nSELECT 2\ngo\n  SELECT 3  \nGO");
        Assert.Equal(3, b.Count);
        Assert.Equal("SELECT 1", b[0].Text.Trim());
        Assert.Equal("SELECT 2", b[1].Text.Trim());
        Assert.Equal("SELECT 3", b[2].Text.Trim());
        Assert.Equal(new[] { 1, 3, 5 }, b.Select(x => x.StartLine).ToArray());
    }

    [Fact]
    public void GoWithACount_RepeatsTheBatch_AndAComment()
    {
        var b = SqlBatchSplitter.Split("INSERT t VALUES (1)\nGO 5 -- five times\nSELECT 1");
        Assert.Equal(2, b.Count);
        Assert.Equal(5, b[0].Repeat);
        Assert.Equal(1, b[1].Repeat);
    }

    [Theory]
    [InlineData("SELECT 'a\nGO\nb'")]                  // inside a string
    [InlineData("/* a\nGO\nb */ SELECT 1")]            // inside a block comment
    [InlineData("SELECT [a\nGO\nb]")]                  // inside a bracketed identifier
    [InlineData("SELECT 1 -- GO")]                     // GO is not alone on its line
    [InlineData("SELECT 1\nGOTO label")]               // a longer word
    [InlineData("SELECT 1\nGO Away")]                  // GO followed by text
    public void GoThatIsNotASeparator_IsLeftAlone(string script) => Assert.Single(SqlBatchSplitter.Split(script));

    [Fact]
    public void EmptyAndCommentOnlyBatches_AreDropped()
    {
        Assert.Empty(SqlBatchSplitter.Split("  \nGO\n-- nothing\nGO\n/* x */\n"));
        Assert.Single(SqlBatchSplitter.Split("GO\nSELECT 1\nGO\nGO"));
    }

    [Fact]
    public void WindowsLineEndings_AndEscapedQuotes_Work()
    {
        var b = SqlBatchSplitter.Split("SELECT 'it''s\r\nGO\r\nstill a string'\r\nGO\r\nSELECT 2");
        Assert.Equal(2, b.Count);
        Assert.Contains("still a string", b[0].Text);
    }
}

[Collection("sql")]
public class TsqlRunnerTests
{
    private readonly SqlFixture F;
    public TsqlRunnerTests(SqlFixture f) => F = f;
    private static long _run = 5000;
    private static int _id = 100;

    private ScheduledJob Job(string name, string sql, int? id = null) => new()
    {
        JobId = id ?? Interlocked.Increment(ref _id), Name = name, JobType = JobType.Tsql, ScheduleType = ScheduleType.Interval, ScheduleExpr = "60", Command = sql, ConnectionId = 1,
        TimeoutSeconds = 60, RunId = Interlocked.Increment(ref _run)
    };

    private async Task<T> Q<T>(string db, string sql) { await using var c = new SqlConnection(F.Cs(db)); return await c.QuerySingleAsync<T>(sql); }

    [Fact]
    public async Task AScriptWithGo_RunsEachBatchInOrder_OnOneConnection()
    {
        if (F.Admin is null) return;
        var r = await F.NewExecutor().ExecuteAsync(Job("go-script", """
            CREATE TABLE #t (V int);
            INSERT #t VALUES (1), (2);
            GO
            INSERT dbo.Scratch SELECT SUM(V) FROM #t;   -- the temp table from batch 1 is still there
            GO 3
            PRINT 'done';
            """));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Equal(3, await Q<int>(F.Src, "SELECT COUNT(*) FROM dbo.Scratch WHERE V = 3"));
        Assert.Contains("done", r.Output);
        await using var c = new SqlConnection(F.Cs(F.Src)); await c.ExecuteAsync("DELETE dbo.Scratch");
    }

    [Fact]
    public async Task AnError_SaysWhereItHappened()
    {
        if (F.Admin is null) return;
        var r = await F.NewExecutor().ExecuteAsync(Job("where-error", "SELECT 1\nGO\nSELECT 1;\n\nSELECT * FROM dbo.NoSuchTable;\nGO\nSELECT 3"));
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Equal(208, r.ExitCode);
        Assert.Contains("Msg 208, Level 16", r.ErrorMessage);
        Assert.Contains("Line 3", r.ErrorMessage);              // line 3 within its batch
        Assert.Contains("script line 5", r.ErrorMessage);       // and in the whole script
        Assert.Contains("batch 2 of 3", r.ErrorMessage);
        Assert.Contains("NoSuchTable", r.ErrorMessage);
    }

    [Fact]
    public async Task TheSessionIsNamedAfterTheJob()
    {
        if (F.Admin is null) return;
        var r = await F.NewExecutor().ExecuteAsync(Job("app-name-job", "PRINT APP_NAME();"));
        Assert.Contains("SqlScheduler: app-name-job", r.Output);
    }

    [Fact]
    public async Task SessionOptions_AreApplied()
    {
        if (F.Admin is null) return;
        var job = Job("session-options", "DECLARE @iso int = (SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID); PRINT CONCAT('ISO=', @iso, ' LT=', @@LOCK_TIMEOUT, ' XA=', CASE WHEN (@@OPTIONS & 16384) = 16384 THEN 1 ELSE 0 END);");
        await F.Options.SaveAsync(new JobOptions { JobId = job.JobId, XactAbort = true, LockTimeoutSeconds = 7, IsolationLevel = (byte)TsqlIsolationLevel.RepeatableRead });
        var r = await F.NewExecutor().ExecuteAsync(job);
        Assert.True(r.Status == JobStatus.Success, r.ErrorMessage);
        Assert.Contains("ISO=3 LT=7000 XA=1", r.Output);   // 3 = repeatable read

        var plain = Job("session-defaults", "PRINT CONCAT('LT=', @@LOCK_TIMEOUT, ' XA=', CASE WHEN (@@OPTIONS & 16384) = 16384 THEN 1 ELSE 0 END);");
        Assert.Contains("LT=-1 XA=0", (await F.NewExecutor().ExecuteAsync(plain)).Output);
    }

    [Fact]
    public async Task ASelectThatIsNotSaved_SaysHowManyRowsItReturned_AndHowToKeepThem()
    {
        if (F.Admin is null) return;
        var r = await F.NewExecutor().ExecuteAsync(Job("unsaved", "SELECT Name FROM dbo.Address; SELECT 1;"));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("returned 4 row(s) in 2 result set(s)", r.Output);
        Assert.Contains("Save the rows this batch returns", r.Output);
    }

    [Fact]
    public async Task AnInsert_StillReportsRowsAffected()
    {
        if (F.Admin is null) return;
        var r = await F.NewExecutor().ExecuteAsync(Job("insert-affected", "INSERT dbo.Scratch VALUES (11), (12);"));
        Assert.Contains("(2) rows affected", r.Output);
        await using var c = new SqlConnection(F.Cs(F.Src)); await c.ExecuteAsync("DELETE dbo.Scratch");
    }

    [Fact]
    public async Task ReplaceEachRun_KeepsOnlyTheLatestAnswer()
    {
        if (F.Admin is null) return;
        var job = Job("replace-run", "SELECT Name FROM dbo.Address");
        await F.Settings.SaveAsync(new ResultSettings { JobId = job.JobId, SaveResults = true, ReplaceEachRun = true });
        var ex = F.NewExecutor();
        await ex.ExecuteAsync(job);
        job.RunId = 777_001;
        var r = await ex.ExecuteAsync(job);
        Assert.Contains("replacing the previous run", r.Output);
        Assert.Equal(3, await Q<int>(F.Res, "SELECT COUNT(*) FROM results.replace_run"));
        Assert.Equal(777_001L, await Q<long>(F.Res, "SELECT DISTINCT RunId FROM results.replace_run"));
    }

    [Fact]
    public async Task SavingAcrossGoBatches_NumbersTheResultSetsInOrder()
    {
        if (F.Admin is null) return;
        var job = Job("two-batches", "SELECT Name FROM dbo.Address\nGO\nSELECT COUNT(*) AS N FROM dbo.Address");
        await F.Settings.SaveAsync(new ResultSettings { JobId = job.JobId, SaveResults = true });
        var r = await F.NewExecutor().ExecuteAsync(job);
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Equal(3, await Q<int>(F.Res, "SELECT COUNT(*) FROM results.two_batches"));
        Assert.Equal(3, await Q<int>(F.Res, "SELECT N FROM results.two_batches_2"));
    }

    [Fact]
    public async Task ATemporaryError_IsRetried_AndThenSucceeds()
    {
        if (F.Admin is null) return;
        // a real deadlock: the job locks A then B; a second connection locks B then A. The job volunteers as the victim.
        var job = Job("deadlock-retry", """
            SET DEADLOCK_PRIORITY LOW;
            BEGIN TRAN;
            UPDATE dbo.LockA SET V = V + 1 WHERE Id = 1;
            WAITFOR DELAY '00:00:03';
            UPDATE dbo.LockB SET V = V + 1 WHERE Id = 1;
            COMMIT;
            """);
        await F.Options.SaveAsync(new JobOptions { JobId = job.JobId, RetryCount = 3, RetryDelaySeconds = 1 });

        await using var other = new SqlConnection(F.Cs(F.Src)); await other.OpenAsync();
        var blocker = Task.Run(async () =>
        {
            await using var tx = other.BeginTransaction();
            await other.ExecuteAsync("UPDATE dbo.LockB SET V = V + 100 WHERE Id = 1", transaction: tx);
            await Task.Delay(1500);                                    // the job now holds A and waits 3 s
            try { await other.ExecuteAsync("UPDATE dbo.LockA SET V = V + 100 WHERE Id = 1", transaction: tx, commandTimeout: 30); tx.Commit(); }
            catch (SqlException) { tx.Rollback(); }
        });
        var r = await F.NewExecutor().ExecuteAsync(job);
        await blocker;
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("failed with a temporary error (error 1205)", r.Output);
    }

    [Fact]
    public async Task ARetriesThatKeepFailing_StopAtTheLimit_AndSayWhy()
    {
        if (F.Admin is null) return;
        F.Profiles[91] = F.ProfileFor(F.Src, "127.0.0.1,1");           // nothing listens on port 1: the connection is refused
        var job = Job("unreachable-retry", "SELECT 1"); job.ConnectionId = 91;
        await F.Options.SaveAsync(new JobOptions { JobId = job.JobId, RetryCount = 2, RetryDelaySeconds = 0 });
        var r = await F.NewExecutor().ExecuteAsync(job);
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.True(r.Output?.Contains("Attempt 1") == true, "exit " + r.ExitCode + ": " + r.ErrorMessage);
        Assert.Contains("Attempt 1 of 3 failed with a temporary error", r.Output);
        Assert.Contains("Attempt 2 of 3 failed with a temporary error", r.Output);
        Assert.DoesNotContain("Attempt 3 of 3", r.Output);
    }

    [Fact]
    public async Task ASyntaxOrPermissionError_IsNotRetried()
    {
        if (F.Admin is null) return;
        var job = Job("no-retry-on-syntax", "SELEC 1");
        await F.Options.SaveAsync(new JobOptions { JobId = job.JobId, RetryCount = 3, RetryDelaySeconds = 0 });
        var r = await F.NewExecutor().ExecuteAsync(job);
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.DoesNotContain("Attempt", r.Output ?? "");
    }

    // ---- test run (preview) -------------------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task TestRun_ShowsMessagesAndTheFirstRows()
    {
        if (F.Admin is null) return;
        var r = await TsqlPreview.RunAsync(F.Cs(F.Src), "PRINT 'hello'; SELECT Name, Balance FROM dbo.Address ORDER BY Name;", null, true, 2, 30, default);
        Assert.True(r.Ok);
        Assert.Contains("hello", r.Messages);
        var set = Assert.Single(r.Sets);
        Assert.Equal(new[] { "Name", "Balance" }, set.Columns);
        Assert.Equal(2, set.Rows.Count);
        Assert.True(set.Truncated);
        Assert.Equal(3, set.TotalRows);
    }

    [Fact]
    public async Task TestRun_RollsBackChanges_WhenAsked()
    {
        if (F.Admin is null) return;
        var rolled = await TsqlPreview.RunAsync(F.Cs(F.Src), "INSERT dbo.Scratch VALUES (901);", null, true, 20, 30, default);
        Assert.True(rolled.Ok); Assert.True(rolled.RolledBack);
        Assert.Equal(0, await Q<int>(F.Src, "SELECT COUNT(*) FROM dbo.Scratch WHERE V = 901"));
        var kept = await TsqlPreview.RunAsync(F.Cs(F.Src), "INSERT dbo.Scratch VALUES (902);", null, false, 20, 30, default);
        Assert.True(kept.Ok); Assert.False(kept.RolledBack);
        Assert.Equal(1, await Q<int>(F.Src, "SELECT COUNT(*) FROM dbo.Scratch WHERE V = 902"));
        await using var c = new SqlConnection(F.Cs(F.Src)); await c.ExecuteAsync("DELETE dbo.Scratch");
    }

    [Fact]
    public async Task TestRun_ReportsAnErrorWithItsPlace()
    {
        if (F.Admin is null) return;
        var r = await TsqlPreview.RunAsync(F.Cs(F.Src), "SELECT 1\nGO\nSELECT * FROM dbo.Missing", null, true, 20, 30, default);
        Assert.False(r.Ok);
        Assert.Contains("Msg 208", r.Error);
        Assert.Contains("batch 2 of 2", r.Error);
        Assert.Single(r.Sets);                                          // what ran before the error is still shown
    }

    // ---- syntax check on save ----------------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task SyntaxCheck_PassesGoodScripts_AndFlagsBadOnes_WithoutRunningAnything()
    {
        if (F.Admin is null) return;
        var good = await TsqlSyntaxCheck.CheckAsync(F.Cs(F.Src), "SELECT 1\nGO\nINSERT dbo.Scratch VALUES (990)", default);
        Assert.NotNull(good); Assert.Empty(good!);
        Assert.Equal(0, await Q<int>(F.Src, "SELECT COUNT(*) FROM dbo.Scratch WHERE V = 990"));   // PARSEONLY: nothing ran

        var bad = await TsqlSyntaxCheck.CheckAsync(F.Cs(F.Src), "SELECT 1\nGO\nSELECT (2\nGO\nUPDATE SET", default);
        Assert.Equal(2, bad!.Count);
        Assert.Contains("batch 2 of 3", bad[0].Message);
        Assert.Contains("script line 3", bad[0].Message);
    }

    [Fact]
    public async Task SyntaxCheck_ReturnsNull_WhenTheServerCannotBeReached()
    {
        if (F.Admin is null) return;
        var cs = new SqlConnectionStringBuilder(F.Cs(F.Src)) { DataSource = "127.0.0.1,1", ConnectTimeout = 3 }.ConnectionString;
        Assert.Null(await TsqlSyntaxCheck.CheckAsync(cs, "SELECT 1", default));
    }

    // ---- failure alerts -----------------------------------------------------------------------------------------------------------------------------
    private sealed class FakeNotifier : IJobFailureNotifier
    {
        public readonly List<string> Told = new();
        public Task NotifyAsync(ScheduledJob job, JobExecutionResult result, DateTime endUtc, CancellationToken ct = default) { Told.Add(job.Name + ":" + result.Status); return Task.CompletedTask; }
    }

    private sealed class FixedExecutor(Func<JobStatus> next) : IJobExecutor
    {
        public bool CanExecute(JobType t) => true;
        public Task<JobExecutionResult> ExecuteAsync(ScheduledJob job, CancellationToken ct = default) { var s = next(); return Task.FromResult(new JobExecutionResult(s, s == JobStatus.Success ? 0 : 1, "out", s == JobStatus.Success ? null : "boom")); }
    }

    [Fact]
    public async Task AFailureAlert_IsSentOnce_WhenAJobStartsFailing_AndAgainAfterARecovery()
    {
        if (F.Admin is null) return;
        var repo = new SqlJobRepository(new SchedulerDbOptions { ConnectionString = F.Cs(F.Ctl) });
        await using (var c = new SqlConnection(F.Cs(F.Ctl)))
            await c.ExecuteAsync("IF NOT EXISTS (SELECT 1 FROM dbo.SqlConnections) INSERT dbo.SqlConnections (Name, ServerInstance, DatabaseName, AuthMode) VALUES (N'src', N'x', N'x', 0)");
        var connId = await Q<int>(F.Ctl, "SELECT MIN(ConnectionId) FROM dbo.SqlConnections");
        var id = await repo.SaveAsync(new ScheduledJob { Name = "alerting-job", ScheduleType = ScheduleType.Interval, ScheduleExpr = "3600", JobType = JobType.Tsql, Command = "SELECT 1", ConnectionId = connId, NextRunTime = DateTime.UtcNow.AddMinutes(-1) });

        var outcomes = new Queue<JobStatus>(new[] { JobStatus.Failed, JobStatus.Failed, JobStatus.TimedOut, JobStatus.Success, JobStatus.Failed });
        var notifier = new FakeNotifier();
        var d = new JobDispatcher(repo, new IJobExecutor[] { new FixedExecutor(() => outcomes.Dequeue()) }, NullLogger<JobDispatcher>.Instance, notifier);
        for (var i = 0; i < 5; i++)
        {
            await using (var c = new SqlConnection(F.Cs(F.Ctl))) await c.ExecuteAsync("UPDATE dbo.ScheduledJobs SET NextRunTime = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE JobId = @id", new { id });
            await d.RunDueJobsAsync(DateTime.UtcNow);
            await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(30));
        }
        // fail (alert), fail again (quiet), timed out after a failure (quiet), success, fail (alert)
        Assert.Equal(new[] { "alerting-job:Failed", "alerting-job:Failed" }, notifier.Told.ToArray());
    }
}
