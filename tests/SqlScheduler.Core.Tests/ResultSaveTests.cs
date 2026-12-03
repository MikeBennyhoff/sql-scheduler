using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using SqlScheduler.Core.Scheduling;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;
using Xunit;

namespace SqlScheduler.Core.Tests;

/// <summary>
/// Saving a T-SQL job's result sets into tables. Needs a real SQL Server: set SQLSCHED_TEST_ADMIN_CONN to a SQL-login connection string with
/// rights to create databases (a scratch/container server). Creates and drops its own databases (SchedTest_*); without the variable these pass vacuously.
/// </summary>
[Collection("sql")]
public class ResultSaveTests
{
    private readonly SqlFixture F;
    private string? Admin => F.Admin;
    private string Cs(string db) => F.Cs(db);
    private string Res => F.Res;
    private string Ctl => F.Ctl;
    private string CsvDir => F.CsvDir;
    private SqlResultSettingsRepository _settings => F.Settings;
    private TsqlJobExecutor _exec;
    private double _maxGb = 8;

    public ResultSaveTests(SqlFixture f) { F = f; _exec = f.Admin is null ? null! : f.NewExecutor(); }
    private void Rebuild() => _exec = F.NewExecutor(_maxGb);

    private static long _run = 1000;
    private ScheduledJob Job(string name, string sql, int jobId = 1) => new()
    {
        JobId = jobId, Name = name, JobType = JobType.Tsql, ScheduleType = ScheduleType.Interval, ScheduleExpr = "60", Command = sql, ConnectionId = 1, TimeoutSeconds = 60, RunId = Interlocked.Increment(ref _run)
    };

    private async Task Save(int jobId, bool on = true, int retention = 30, int maxRows = 100_000, string? csv = null)
        => await _settings.SaveAsync(new ResultSettings { JobId = jobId, SaveResults = on, RetentionDays = retention, MaxRows = maxRows, CsvFolder = csv });

    private async Task<T> ResQ0<T>(string sql) { await using var c = new SqlConnection(Cs(Ctl)); return await c.QuerySingleAsync<T>(sql); }
    private async Task<T> ResQ<T>(string sql, object? p = null) { await using var c = new SqlConnection(Cs(Res)); return await c.QuerySingleAsync<T>(sql, p); }

    [Fact]
    public async Task SavesRowsAsARealTable_WithRunStamp_AndKeepsNullsAndUnicode()
    {
        if (Admin is null) return;
        await Save(1);
        var r = await _exec.ExecuteAsync(Job("Nightly addresses!", "SELECT Name, Address, Phone, Born, Balance, Active FROM dbo.Address ORDER BY Name"));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("Saved 3 row(s) of result set 1 to results.[Nightly_addresses]", r.Output);
        Assert.Equal(3, await ResQ<int>("SELECT COUNT(*) FROM results.Nightly_addresses"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(DISTINCT RunId) FROM results.Nightly_addresses"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM results.Nightly_addresses WHERE Address IS NULL AND Phone IS NULL AND Born IS NULL"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM results.Nightly_addresses WHERE Name = N'日本語 名前' AND Address = N'東京' AND Balance = -7.25"));
        Assert.Equal("nvarchar(100)|decimal(12,2)|date", await ResQ<string>(
            "SELECT (SELECT TYPE_NAME(user_type_id) + '(' + CAST(max_length/2 AS varchar) + ')' FROM sys.columns WHERE object_id = OBJECT_ID('results.Nightly_addresses') AND name = 'Name') + '|' + " +
            "(SELECT 'decimal(' + CAST(precision AS varchar) + ',' + CAST(scale AS varchar) + ')' FROM sys.columns WHERE object_id = OBJECT_ID('results.Nightly_addresses') AND name = 'Balance') + '|' + " +
            "(SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('results.Nightly_addresses') AND name = 'Born')"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM dbo.ResultTables WHERE JobId = 1 AND TableName = 'Nightly_addresses'"));
    }

    [Fact]
    public async Task EveryRunIsKept_EachWithItsOwnRunId()
    {
        if (Admin is null) return;
        await Save(2);
        await _exec.ExecuteAsync(Job("runs", "SELECT Name FROM dbo.Address", 2));
        await _exec.ExecuteAsync(Job("runs", "SELECT Name FROM dbo.Address", 2));
        Assert.Equal(6, await ResQ<int>("SELECT COUNT(*) FROM results.runs"));
        Assert.Equal(2, await ResQ<int>("SELECT COUNT(DISTINCT RunId) FROM results.runs"));
    }

    [Fact]
    public async Task EachResultSetGetsItsOwnTable()
    {
        if (Admin is null) return;
        await Save(3);
        var r = await _exec.ExecuteAsync(Job("multi", "SELECT Name FROM dbo.Address; SELECT COUNT(*) AS N FROM dbo.Address;", 3));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Equal(3, await ResQ<int>("SELECT COUNT(*) FROM results.multi"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM results.multi_2"));
        Assert.Equal(3, await ResQ<int>("SELECT N FROM results.multi_2"));
    }

    [Fact]
    public async Task SavingOff_RunsAsBefore_AndCreatesNothing()
    {
        if (Admin is null) return;
        await Save(4, on: false);
        var r = await _exec.ExecuteAsync(Job("off", "SELECT Name FROM dbo.Address", 4));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("returned 3 row(s)", r.Output);
        Assert.Equal(0, await ResQ<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'off'"));
    }

    [Fact]
    public async Task NoSettingsRow_RunsAsBefore()
    {
        if (Admin is null) return;
        var r = await _exec.ExecuteAsync(Job("nosettings", "SELECT Name FROM dbo.Address", 44));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("returned 3 row(s)", r.Output);
    }

    [Fact]
    public async Task NewColumnsAreAdded_ShortStringsFit_StringsAreWidened()
    {
        if (Admin is null) return;
        await Save(5);
        await _exec.ExecuteAsync(Job("evolve", "SELECT CAST('a' AS varchar(10)) AS Code", 5));
        var r = await _exec.ExecuteAsync(Job("evolve", "SELECT CAST('a longer value' AS varchar(40)) AS Code, 7 AS Extra", 5));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Equal(40, await ResQ<int>("SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID('results.evolve') AND name = 'Code'"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM results.evolve WHERE Extra = 7"));
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM results.evolve WHERE Extra IS NULL"));   // the earlier run's row
        var r3 = await _exec.ExecuteAsync(Job("evolve", "SELECT CAST('x' AS varchar(5)) AS Code", 5));
        Assert.Equal(JobStatus.Success, r3.Status);
        Assert.Equal(40, await ResQ<int>("SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID('results.evolve') AND name = 'Code'"));
    }

    [Fact]
    public async Task AChangedColumnType_FailsClearly_AndSavesNothingFromThatRun()
    {
        if (Admin is null) return;
        await Save(6);
        await _exec.ExecuteAsync(Job("conflict", "SELECT 1 AS Amount", 6));
        var r = await _exec.ExecuteAsync(Job("conflict", "SELECT CAST('text' AS varchar(10)) AS Amount", 6));
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Contains("Amount", r.ErrorMessage);
        Assert.Contains("changed type", r.ErrorMessage);
        Assert.Equal(1, await ResQ<int>("SELECT COUNT(*) FROM results.conflict"));   // only the first run's row
    }

    [Fact]
    public async Task ARowLimit_CutsTheResult_AndSaysSo()
    {
        if (Admin is null) return;
        await Save(7, maxRows: 2);
        var r = await _exec.ExecuteAsync(Job("capped", "SELECT Name FROM dbo.Address", 7));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("CUT at the 2-row limit", r.Output);
        Assert.Equal(2, await ResQ<int>("SELECT COUNT(*) FROM results.capped"));
    }

    [Fact]
    public async Task RowsOlderThanTheRetention_AreRemoved_NewOnesStay()
    {
        if (Admin is null) return;
        await Save(8, retention: 1);
        await _exec.ExecuteAsync(Job("retain", "SELECT Name FROM dbo.Address", 8));
        await using (var c = new SqlConnection(Cs(Res))) await c.ExecuteAsync("UPDATE results.retain SET RunTimeUtc = DATEADD(DAY, -5, RunTimeUtc), RunId = 1");
        var r = await _exec.ExecuteAsync(Job("retain", "SELECT Name FROM dbo.Address", 8));
        Assert.Contains("Removed 3 saved row(s) older than 1 days", r.Output);
        Assert.Equal(3, await ResQ<int>("SELECT COUNT(*) FROM results.retain"));
        Assert.Equal(0, await ResQ<int>("SELECT COUNT(*) FROM results.retain WHERE RunId = 1"));
    }

    [Fact]
    public async Task RetentionZero_KeepsEverything()
    {
        if (Admin is null) return;
        await Save(9, retention: 0);
        await _exec.ExecuteAsync(Job("forever", "SELECT Name FROM dbo.Address", 9));
        await using (var c = new SqlConnection(Cs(Res))) await c.ExecuteAsync("UPDATE results.forever SET RunTimeUtc = DATEADD(YEAR, -3, RunTimeUtc)");
        await _exec.ExecuteAsync(Job("forever", "SELECT Name FROM dbo.Address", 9));
        Assert.Equal(6, await ResQ<int>("SELECT COUNT(*) FROM results.forever"));
    }

    [Fact]
    public async Task ACsvIsWritten_WithQuotingAndUnicode_OnlyOnSuccess()
    {
        if (Admin is null) return;
        await Save(10, csv: CsvDir);
        var r = await _exec.ExecuteAsync(Job("csvjob", "SELECT Name, Address FROM dbo.Address ORDER BY Name", 10));
        Assert.Equal(JobStatus.Success, r.Status);
        var file = Directory.GetFiles(CsvDir, "csvjob_*_1.csv").Single();
        var text = File.ReadAllText(file);
        Assert.StartsWith("Name,Address", text.TrimStart('﻿'));
        Assert.Contains("\"Ada, \"\"Countess\"\" Lovelace\"", text);
        Assert.Contains("日本語 名前,東京", text);
        Assert.Empty(Directory.GetFiles(CsvDir, "*.tmp"));

        // a failing run leaves no CSV behind
        await _exec.ExecuteAsync(Job("csvjob2", "SELECT 1 AS Amount", 11));   // no settings for 11: nothing saved
        await Save(12, csv: CsvDir);
        await _exec.ExecuteAsync(Job("csvbad", "SELECT 1 AS Amount", 12));
        var before = Directory.GetFiles(CsvDir).Length;
        var bad = await _exec.ExecuteAsync(Job("csvbad", "SELECT CAST('x' AS varchar(5)) AS Amount", 12));
        Assert.Equal(JobStatus.Failed, bad.Status);
        Assert.Equal(before, Directory.GetFiles(CsvDir).Length);
        Assert.Empty(Directory.GetFiles(CsvDir, "*.tmp"));
    }

    [Fact]
    public async Task ARelativeCsvFolder_IsRefused()
    {
        if (Admin is null) return;
        await Save(13, csv: @"..\somewhere");
        var r = await _exec.ExecuteAsync(Job("badcsv", "SELECT 1 AS A", 13));
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Contains("CSV folder", r.ErrorMessage);
    }

    [Fact]
    public async Task JobNamesThatCollapseToTheSameTableName_GetSeparateTables()
    {
        if (Admin is null) return;
        await Save(14); await Save(15);
        await _exec.ExecuteAsync(Job("a b", "SELECT 1 AS V", 14));
        await _exec.ExecuteAsync(Job("a-b", "SELECT 2 AS V", 15));
        Assert.Equal(1, await ResQ<int>("SELECT V FROM results.a_b"));
        Assert.Equal(2, await ResQ<int>("SELECT V FROM results.a_b_15"));
    }

    [Fact]
    public async Task UnnamedDuplicateAndReservedColumnNames_AreMadeUsable()
    {
        if (Admin is null) return;
        await Save(16);
        var r = await _exec.ExecuteAsync(Job("odd", "SELECT 1, 2, 3 AS X, 4 AS X, 5 AS RunId", 16));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Equal("Column1,Column2,X,X_2,RunId_2", await ResQ<string>(
            "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('results.odd') AND name NOT IN ('RunId','RunTimeUtc')"));
    }

    [Fact]
    public async Task ASelectThatFailsPartWay_SavesNothing()
    {
        if (Admin is null) return;
        await Save(17);
        var r = await _exec.ExecuteAsync(Job("halfway", "SELECT Name, 1 / CASE WHEN Name = N'Grace Hopper' THEN 0 ELSE 1 END AS Q FROM dbo.Address ORDER BY Name", 17));
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Equal(0, await ResQ<int>("IF OBJECT_ID('dbo.ResultTables') IS NULL SELECT 0 ELSE EXEC('SELECT COUNT(*) FROM dbo.ResultTables WHERE JobId = 17')"));   // no catalog row either: the whole run rolled back
        Assert.Equal(0, await ResQ<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'halfway'"));
    }

    [Fact]
    public async Task ADatabaseAtItsSizeLimit_RefusesTheRun()
    {
        if (Admin is null) return;
        _maxGb = 0.000001; Rebuild();
        await Save(18);
        var r = await _exec.ExecuteAsync(Job("toobig", "SELECT 1 AS A", 18));
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Contains("limit", r.ErrorMessage);
    }

    [Fact]
    public async Task ABatchWithNoResultSet_SavesNothing_AndSaysSo()
    {
        if (Admin is null) return;
        await Save(19);
        var r = await _exec.ExecuteAsync(Job("noset", "DECLARE @x int = 1;", 19));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("no result set", r.Output);
    }

    [Fact]
    public async Task ManyRows_AreSaved()
    {
        if (Admin is null) return;
        await Save(20);
        var r = await _exec.ExecuteAsync(Job("big", "SELECT TOP (42000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N, REPLICATE('x', 50) AS Pad FROM sys.all_objects a CROSS JOIN sys.all_objects b", 20));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Equal(42000, await ResQ<int>("SELECT COUNT(*) FROM results.big"));
    }

    [Fact]
    public async Task ThroughTheDispatcher_RunIdIsTheHistoryId_AndDeletingTheJobRemovesItsSettings()
    {
        if (Admin is null) return;
        var repo = new SqlJobRepository(new SchedulerDbOptions { ConnectionString = Cs(Ctl) });
        await using (var rs = new SqlConnection(Cs(Ctl))) await rs.ExecuteAsync("DBCC CHECKIDENT ('dbo.ScheduledJobs', RESEED, 5000)");   // job ids well away from the fixed ids the other tests use
        // a real connection row so the job's FK is satisfied; the executor itself is given the fake repository that points at the source database
        await using (var c = new SqlConnection(Cs(Ctl)))
            await c.ExecuteAsync("IF NOT EXISTS (SELECT 1 FROM dbo.SqlConnections) INSERT dbo.SqlConnections (Name, ServerInstance, DatabaseName, AuthMode) VALUES (N'src', N'x', N'x', 0)");
        var id = await repo.SaveAsync(new ScheduledJob
        {
            Name = "Dispatched addresses", ScheduleType = ScheduleType.Interval, ScheduleExpr = "3600", JobType = JobType.Tsql, Command = "SELECT Name, Phone FROM dbo.Address",
            ConnectionId = await ResQ0<int>("SELECT MIN(ConnectionId) FROM dbo.SqlConnections"), TimeoutSeconds = 60, NextRunTime = DateTime.UtcNow.AddMinutes(-1)
        });
        await Save(id, retention: 30);
        var d = new JobDispatcher(repo, new IJobExecutor[] { _exec }, NullLogger<JobDispatcher>.Instance);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(60));

        var job = (await repo.ListAllAsync()).Single(j => j.JobId == id);
        Assert.Equal(JobStatus.Success, job.LastStatus);
        await using var ctl = new SqlConnection(Cs(Ctl));
        var hist = await ctl.QuerySingleAsync<(long HistoryId, string Output)>("SELECT HistoryId, Output FROM dbo.JobHistory WHERE JobId = @id", new { id });
        Assert.Contains("Saved 3 row(s)", hist.Output);
        Assert.Equal(hist.HistoryId, await ResQ<long>("SELECT DISTINCT RunId FROM results.Dispatched_addresses"));

        Assert.Equal(JobDeleteResult.Deleted, await repo.DeleteAsync(id));
        Assert.Equal(0, await ctl.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.JobResultSettings WHERE JobId = @id", new { id }));
        Assert.Equal(3, await ResQ<int>("SELECT COUNT(*) FROM results.Dispatched_addresses"));   // the saved rows stay: they are the user's data
    }

    [Theory]
    [InlineData("Nightly sales ETL", "Nightly_sales_ETL")]
    [InlineData("  weird]; DROP TABLE x;--", "weird_DROP_TABLE_x")]
    [InlineData("1st job", "j_1st_job")]
    [InlineData("日本語", "job")]
    public void TableNamesAreSanitised(string job, string expected) => Assert.Equal(expected, ResultWriter.SanitizeName(job));
}
