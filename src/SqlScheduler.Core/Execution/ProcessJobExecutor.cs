using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// Runs powershell/python/cmd jobs. One shape serves all three — only the resolved
/// exe + argument string differ. Kills the whole process tree on timeout so a Python/
/// PowerShell job that spawned children can't outlive its own cancellation.
/// </summary>
public sealed class ProcessJobExecutor : IJobExecutor
{
    private readonly Func<ScheduledJob, string?> _trust;

    private readonly RunAsAccountRepository? _accounts;
    private readonly ICredentialProtector? _protector;

    /// <param name="trust">Why this job's files may not be run, or null. Defaults to the file permission check; tests that run from shared folders replace it.</param>
    /// <param name="accounts">Saved Windows accounts, for jobs that run as one.</param>
    public ProcessJobExecutor(Func<ScheduledJob, string?>? trust = null, RunAsAccountRepository? accounts = null, ICredentialProtector? protector = null)
    {
        _trust = trust ?? TrustProblem;
        _accounts = accounts;
        _protector = protector;
    }

    /// <summary>Only administrators and the service account may be able to change what the job runs. A cmd command line is not parsed; its working folder is checked.</summary>
    public static string? TrustProblem(ScheduledJob job)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var dir = ResolveWorkingDirectory(job);
        string? script = job.JobType is JobType.PowerShell or JobType.Python
            ? (Path.IsPathRooted(job.Command) ? job.Command : Path.Combine(dir, job.Command))
            : null;
        var paths = new List<string?> { script, string.IsNullOrWhiteSpace(job.WorkingDirectory) ? null : dir };
        if (job.JobType == JobType.Python && !string.IsNullOrWhiteSpace(job.InterpreterPath))
        {
            paths.Add(job.InterpreterPath);
            paths.AddRange(PythonEnvironmentPaths(job.InterpreterPath));
        }
        return Security.FileTrust.Problem(paths.ToArray());
    }

    /// <summary>What a virtual environment loads besides its own python.exe: its settings, its packages and the base Python it names.</summary>
    public static IReadOnlyList<string> PythonEnvironmentPaths(string interpreter)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(interpreter.Trim().Trim('"')));
        foreach (var root in new[] { folder, folder is null ? null : Path.GetDirectoryName(folder) })
        {
            var config = root is null ? null : Path.Combine(root, "pyvenv.cfg");
            if (config is null || !File.Exists(config)) continue;
            var paths = new List<string> { config, Path.Combine(root!, "Lib", "site-packages") };
            var home = File.ReadLines(config).Select(l => l.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == "home")?[1].Trim();
            if (!string.IsNullOrEmpty(home)) paths.AddRange([home, Path.Combine(home, "python.exe"), Path.Combine(home, "Lib")]);
            return paths;
        }
        return [];
    }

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

        string? unsafeFiles;
        try { unsafeFiles = _trust(job); }
        catch (Exception ex) { unsafeFiles = $"The job's files could not be checked: {ex.Message}"; }
        if (unsafeFiles is not null)
            return new JobExecutionResult(JobStatus.Failed, null, null, unsafeFiles);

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

        // WHY: touching psi.Environment copies the SERVICE's whole environment (its TEMP, profile folders and anything held in
        // variables) into the child. Untouched, Windows gives a run-as process the account's own. So run-as Python gets the
        // same three settings as command-line options instead.
        if (job.JobType == JobType.Python && job.RunAsAccountId is not null)
        {
            psi.Arguments = "-X utf8 -u " + psi.Arguments;
        }
        else if (job.JobType == JobType.Python)
        {
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONUNBUFFERED"] = "1";   // output survives a crash or a timeout kill
        }

        var stdout = new OutputCapture();
        var stderr = new OutputCapture();

        using var process = new Process { StartInfo = psi };
        using var group = OperatingSystem.IsWindows() ? new ProcessGroup() : null;

        // INVARIANT: a job with a Run as account either runs as that account or fails. It never runs as the service instead.
        if (job.RunAsAccountId is not null && RunAsLengthProblem(job) is { } tooLong)
            return new JobExecutionResult(JobStatus.Failed, null, null, tooLong);
        if (job.RunAsAccountId is int accountId)
        {
            if (!OperatingSystem.IsWindows() || _accounts is null || _protector is null)
                return new JobExecutionResult(JobStatus.Failed, null, null, "This job runs as a saved Windows account, which this scheduler cannot do here.");
            try
            {
                using var signedIn = await RunAsSignIn.SignInAsync(accountId, _accounts, _protector, ct);
                using (var identity = new WindowsIdentity(signedIn.Token.DangerousGetHandle()))
                    ServiceDesktopAccess.Allow(identity.User!);
                psi.UserName = signedIn.User;
                psi.Domain = signedIn.Domain ?? "";
                psi.PasswordInClearText = signedIn.Password;
                psi.LoadUserProfile = false;
                // the service's own folder is closed to other accounts
                if (psi.WorkingDirectory == Environment.CurrentDirectory) psi.WorkingDirectory = Environment.SystemDirectory;
                stdout.Append($"Ran as {signedIn.UserName}\n");
            }
            catch (Exception ex)
            {
                return new JobExecutionResult(JobStatus.Failed, null, null, ex.Message);
            }
        }

        try
        {
            process.Start();
            if (job.RunAsAccountId is not null && OperatingSystem.IsWindows() && !group!.Add(process))
                stdout.Append("WARNING: programs this job starts cannot be stopped with it if it times out.\n");
        }
        catch (Exception ex)
        {
            return new JobExecutionResult(JobStatus.Failed, null, null, $"Failed to start process '{exe}': {ex.Message}");
        }
        finally
        {
            if (job.RunAsAccountId is not null && OperatingSystem.IsWindows()) psi.PasswordInClearText = null;
        }

        // read in fixed-size blocks: a line-based reader holds a whole line in memory, however long it is
        var reading = Task.WhenAll(PumpAsync(process.StandardOutput, stdout), PumpAsync(process.StandardError, stderr));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(job.TimeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            await reading.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (job.RunAsAccountId is not null && OperatingSystem.IsWindows()) group!.Kill();
            TryKillTree(process);
            await WaitBrieflyAsync(process, reading);   // let the redirected streams drain so the partial output is complete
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

    private static async Task PumpAsync(StreamReader reader, OutputCapture into)
    {
        var buffer = new char[4096];
        int n;
        while ((n = await reader.ReadAsync(buffer)) > 0)
            into.Append(new string(buffer, 0, n).Replace("\r", ""));   // keep draining after the cap, or the process blocks
    }

    private static async Task WaitBrieflyAsync(Process process, Task reading)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(limit.Token); await reading.WaitAsync(limit.Token); }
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

    /// <summary>
    /// Always a full path: a bare name is looked up in the application and current folders first. PowerShell 7 (pwsh.exe) is
    /// not installed on a fresh Windows 11 box; Windows PowerShell 5.1 always is.
    /// </summary>
    public static string PowerShellExe()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "pwsh.exe");
                if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    public static string CmdExe() => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void TryKillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch { /* best-effort — process may have already exited */ }
    }

    /// <summary>Windows allows only 1,024 characters when it starts a program as another user.</summary>
    public static string? RunAsLengthProblem(ScheduledJob job)
    {
        string exe, args;
        try { (exe, args) = ResolveLaunch(job); }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException) { return null; }
        var length = exe.Length + args.Length + 12;
        return length <= 1024 ? null
            : $"A job that runs as an account can be at most 1,024 characters in all (this one is {length}). Put the commands in a script file and run that.";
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
            JobType.Cmd => (CmdExe(), $"/c {job.Command}{scriptArgs}"),
            _ => throw new NotSupportedException($"{job.JobType} is not a process job type.")
        };
    }
}
