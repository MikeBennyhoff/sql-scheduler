using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using Xunit;

namespace SqlScheduler.Core.Tests;

public class ProcessJobExecutorTests
{
    private static ScheduledJob MakeJob(JobType type, string command, string? interpreterPath = null, int timeout = 10) => new()
    {
        Name = "test",
        ScheduleType = ScheduleType.Interval,
        ScheduleExpr = "60",
        JobType = type,
        Command = command,
        InterpreterPath = interpreterPath,
        TimeoutSeconds = timeout
    };

    [Fact]
    public async Task Cmd_SuccessfulEcho_CapturesOutputAndExitZero()
    {
        var executor = new ProcessJobExecutor();
        var job = MakeJob(JobType.Cmd, "echo hello-scheduler");

        var result = await executor.ExecuteAsync(job);

        Assert.Equal(JobStatus.Success, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello-scheduler", result.Output);
    }

    [Fact]
    public async Task Cmd_SuccessfulRun_HasNoErrorText_NotEvenAStrayNewline()
    {
        // regression: the end-of-stream null line used to be appended as "\n", so every successful run stored ErrorMessage = "\n"
        var result = await new ProcessJobExecutor().ExecuteAsync(MakeJob(JobType.Cmd, "echo ok"));

        Assert.Equal(JobStatus.Success, result.Status);
        Assert.Null(result.ErrorMessage);
        Assert.Equal("ok", result.Output!.Trim());
    }

    [Fact]
    public async Task Cmd_StderrOnly_IsReportedAsErrorText()
    {
        var result = await new ProcessJobExecutor().ExecuteAsync(MakeJob(JobType.Cmd, "echo problem 1>&2"));

        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.Contains("problem", result.ErrorMessage);
    }

    [Fact]
    public async Task Cmd_NonZeroExit_IsFailed()
    {
        var executor = new ProcessJobExecutor();
        var job = MakeJob(JobType.Cmd, "exit 7");

        var result = await executor.ExecuteAsync(job);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.Equal(7, result.ExitCode);
    }

    [Fact]
    public async Task Cmd_ExceedsTimeout_IsTimedOutAndKilled()
    {
        var executor = new ProcessJobExecutor();
        var job = MakeJob(JobType.Cmd, "ping -n 30 127.0.0.1", timeout: 1);

        var result = await executor.ExecuteAsync(job);

        Assert.Equal(JobStatus.TimedOut, result.Status);
    }

    [Fact]
    public async Task Python_MissingInterpreterPath_FailsWithoutSharedFallback()
    {
        var executor = new ProcessJobExecutor();
        var job = MakeJob(JobType.Python, "script.py", interpreterPath: null);

        var result = await executor.ExecuteAsync(job);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.Contains("no shared interpreter fallback", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cmd_QuotedExePathWithSpaces_Runs()
    {
        // A common way to register a program as a job: a Cmd job whose command is a quoted exe path under "Program Files".
        var dir = Path.Combine(Path.GetTempPath(), "sqlsched cmd " + Guid.NewGuid().ToString("N"), "my folder");
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "who ami.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), exe);

            var result = await new ProcessJobExecutor().ExecuteAsync(MakeJob(JobType.Cmd, "\"" + exe + "\""));

            Assert.Equal(JobStatus.Success, result.Status);
            Assert.Equal(0, result.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(result.Output));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(dir)!, true); } catch { } }
    }
}
