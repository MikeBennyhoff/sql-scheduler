using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using Xunit;

namespace SqlScheduler.Core.Tests;

/// <summary>Runs REAL python through the executor. Passes vacuously when no interpreter is available (set SQLSCHED_TEST_PYTHON).</summary>
public class PythonJobTests : IDisposable
{
    private static readonly string? Python = FindPython();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlsched-py-" + Guid.NewGuid().ToString("N"));

    public PythonJobTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static string? FindPython()
    {
        var env = Environment.GetEnvironmentVariable("SQLSCHED_TEST_PYTHON");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var venv = @"C:\SqlSchedulerTests\.venv\Scripts\python.exe";
        return File.Exists(venv) ? venv : null;
    }

    private string Script(string body)
    {
        var path = Path.Combine(_dir, "job.py");
        File.WriteAllText(path, body);
        return path;
    }

    private ScheduledJob Job(string script, string? args = null, string? workDir = null, int timeout = 30) => new()
    {
        Name = "py", ScheduleType = ScheduleType.Interval, ScheduleExpr = "60", JobType = JobType.Python,
        Command = script, Arguments = args, WorkingDirectory = workDir, InterpreterPath = Python, TimeoutSeconds = timeout
    };

    [Fact]
    public async Task Python_RunsScript_CapturesStdoutAndArguments()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("import sys\nprint('hi', sys.argv[1:])"), "a b"));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("hi ['a', 'b']", r.Output);
    }

    [Fact]
    public async Task Python_ScriptPathWithSpaces_Works()
    {
        if (Python is null) return;
        var spaced = Path.Combine(_dir, "my folder");
        Directory.CreateDirectory(spaced);
        var path = Path.Combine(spaced, "my job.py");
        File.WriteAllText(path, "print('spaced-ok')");
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(path));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("spaced-ok", r.Output);
    }

    [Fact]
    public async Task Python_NonZeroExit_IsFailedWithTraceback()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("raise SystemExit(3)")));
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Equal(3, r.ExitCode);
        var r2 = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("raise ValueError('boom')")));
        Assert.Equal(JobStatus.Failed, r2.Status);
        Assert.Contains("boom", r2.ErrorMessage);
    }

    [Fact]
    public async Task Python_Utf8Output_IsNotGarbled()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("print('caf\u00e9 \u2713 \u00fc')")));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("caf\u00e9 \u2713 \u00fc", r.Output);
    }

    [Fact]
    public async Task Python_DefaultWorkingDirectory_IsTheScriptsFolder()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("import os\nprint('cwd=' + os.getcwd())")));
        Assert.Equal(JobStatus.Success, r.Status);
        Assert.Contains("cwd=" + _dir, r.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Python_ExplicitWorkingDirectory_IsHonoured()
    {
        if (Python is null) return;
        var wd = Path.Combine(_dir, "wd"); Directory.CreateDirectory(wd);
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("import os\nprint('cwd=' + os.getcwd())"), workDir: wd));
        Assert.Contains("cwd=" + wd, r.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Python_Timeout_KillsAndReportsTimedOut()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("import time\nprint('start', flush=True)\ntime.sleep(60)"), timeout: 2));
        Assert.Equal(JobStatus.TimedOut, r.Status);
        Assert.Contains("start", r.Output);
    }

    [Fact]
    public async Task Python_PartialOutputBeforeCrash_IsKept()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Script("print('step 1')\nraise RuntimeError('x')")));
        Assert.Contains("step 1", r.Output);
    }

    [Fact]
    public async Task Python_InterpreterDoesNotExist_FailsClearly()
    {
        var job = Job("x.py"); job.InterpreterPath = @"C:\nope\python.exe";
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(job);
        Assert.Equal(JobStatus.Failed, r.Status);
        Assert.Contains("python.exe", r.ErrorMessage);
    }

    [Fact]
    public async Task Python_ScriptMissing_FailsBeforeStart()
    {
        if (Python is null) return;
        var r = await new ProcessJobExecutor(_ => null).ExecuteAsync(Job(Path.Combine(_dir, "missing.py")));
        Assert.Equal(JobStatus.Failed, r.Status);
    }
}
