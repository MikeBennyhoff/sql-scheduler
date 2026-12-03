using System.Diagnostics;
using System.Text;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// Runs powershell/python/cmd jobs. One shape serves all three — only the resolved
/// exe + argument string differ. Kills the whole process tree on timeout so a Python/
/// PowerShell job that spawned children can't outlive its own cancellation.
/// </summary>
public sealed class ProcessJobExecutor : IJobExecutor
{
    public bool CanExecute(JobType jobType) =>
        jobType is JobType.PowerShell or JobType.Python or JobType.Cmd;

    public async Task<JobExecutionResult> ExecuteAsync(ScheduledJob job, CancellationToken ct = default)
    {
        string exe, args;
        try
        {
            (exe, args) = ResolveLaunch(job);
        }
        catch (InvalidOperationException ex)
        {
            return new JobExecutionResult(JobStatus.Failed, null, null, ex.Message);
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = ResolveWorkingDirectory(job),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Python on Windows writes to a pipe in the legacy code page unless told otherwise, which turns
            // any non-ASCII output into garbage; force UTF-8 on both ends.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (job.JobType == JobType.Python)
        {
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONUNBUFFERED"] = "1";   // output survives a crash or a timeout kill
        }

        var stdout = new OutputCapture();
        var stderr = new OutputCapture();

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        // e.Data is null once at end-of-stream; appending that as "\n" made EVERY run carry a stray newline as its error text,
        // so a successful job looked like it had an (empty) error and the History page showed that instead of the output.
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.Append(e.Data + "\n"); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.Append(e.Data + "\n"); };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new JobExecutionResult(JobStatus.Failed, null, null, $"Failed to start process '{exe}': {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(job.TimeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            await WaitBrieflyAsync(process);   // let the redirected streams drain so the partial output is complete
            if (ct.IsCancellationRequested)
            {
                // The service is stopping — not the job's fault, so not reported as a timeout.
                return new JobExecutionResult(JobStatus.Failed, null, stdout.ToString(),
                    "Interrupted: the scheduler service was stopping, so the job was killed.");
            }
            return new JobExecutionResult(
                JobStatus.TimedOut,
                null,
                stdout.ToString(),
                $"Job exceeded its {job.TimeoutSeconds}s timeout and was killed.");
        }

        var output = stdout.ToString();
        var error = stderr.ToString();
        var status = process.ExitCode == 0 ? JobStatus.Success : JobStatus.Failed;
        return new JobExecutionResult(status, process.ExitCode, output, string.IsNullOrWhiteSpace(error) ? null : error);
    }

    private static async Task WaitBrieflyAsync(Process process)
    {
        try { await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token); }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// Explicit WorkingDirectory wins. Otherwise a script runs from its own folder (so relative paths such as
    /// a config file next to it work) — never the service's own directory, which for a Windows service is
    /// System32.
    /// </summary>
    internal static string ResolveWorkingDirectory(ScheduledJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.WorkingDirectory)) return job.WorkingDirectory;
        if (job.JobType is JobType.Python or JobType.PowerShell && Path.IsPathRooted(job.Command))
        {
            var dir = Path.GetDirectoryName(job.Command);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
        }
        return Environment.CurrentDirectory;
    }

    /// <summary>PowerShell 7 (pwsh.exe) is not installed on a fresh Windows 11 box; Windows PowerShell 5.1 always is.</summary>
    internal static string PowerShellExe()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { if (File.Exists(Path.Combine(dir.Trim('"'), "pwsh.exe"))) return "pwsh.exe"; } catch { }
        }
        return "powershell.exe";
    }

    private static void TryKillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch { /* best-effort — process may have already exited */ }
    }

    private static (string Exe, string Args) ResolveLaunch(ScheduledJob job)
    {
        var scriptArgs = string.IsNullOrWhiteSpace(job.Arguments) ? "" : " " + job.Arguments;
        return job.JobType switch
        {
            JobType.PowerShell => (PowerShellExe(), $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{job.Command}\"{scriptArgs}"),
            JobType.Python => (
                string.IsNullOrWhiteSpace(job.InterpreterPath)
                    ? throw new InvalidOperationException("Python jobs require InterpreterPath — no shared interpreter fallback.")
                    : job.InterpreterPath,
                $"\"{job.Command}\"{scriptArgs}"),
            JobType.Cmd => ("cmd.exe", $"/c {job.Command}{scriptArgs}"),
            _ => throw new NotSupportedException($"{job.JobType} is not a process job type.")
        };
    }
}
