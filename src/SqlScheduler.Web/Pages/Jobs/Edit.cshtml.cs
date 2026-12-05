using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Cronos;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Security;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Web.Pages.Jobs;

public class EditModel : PageModel
{
    private readonly IJobRepository _jobs;
    private readonly ISqlConnectionRepository _connections;
    private readonly IResultSettingsRepository _resultSettings;
    private readonly IJobOptionsRepository _jobOptions;
    private readonly ICredentialProtector _protector;

    private readonly ResultsDbOptions _results;
    private readonly RunAsAccountRepository _accounts;

    public IReadOnlyList<RunAsAccount> Accounts { get; private set; } = [];

    public EditModel(IJobRepository jobs, ISqlConnectionRepository connections, IResultSettingsRepository resultSettings,
        IJobOptionsRepository jobOptions, ICredentialProtector protector, ResultsDbOptions results, RunAsAccountRepository accounts)
    {
        _accounts = accounts;
        _results = results;
        _jobs = jobs;
        _connections = connections;
        _resultSettings = resultSettings;
        _jobOptions = jobOptions;
        _protector = protector;
    }

    [BindProperty]
    public JobInput Input { get; set; } = new();

    public IReadOnlyList<SqlConnectionProfile> Connections { get; private set; } = Array.Empty<SqlConnectionProfile>();

    public bool IsNew => Input.JobId == 0;

    public async Task OnGetAsync(int? jobId)
    {
        Connections = await _connections.ListAsync();
        Accounts = await _accounts.ListAsync();
        if (jobId is int id)
        {
            var job = (await _jobs.ListAllAsync()).FirstOrDefault(j => j.JobId == id);
            if (job is not null)
            {
                Input = JobInput.FromModel(job);
                var rs = await _resultSettings.GetAsync(id);
                if (rs is not null)
                {
                    Input.SaveResults = rs.SaveResults; Input.ResultTargetConnectionId = rs.TargetConnectionId;
                    Input.RetentionDays = rs.RetentionDays; Input.MaxRows = rs.MaxRows; Input.CsvFolder = rs.CsvFolder; Input.ReplaceEachRun = rs.ReplaceEachRun;
                }
                var jo = await _jobOptions.GetAsync(id);
                if (jo is not null)
                {
                    Input.RetryCount = jo.RetryCount; Input.RetryDelaySeconds = jo.RetryDelaySeconds; Input.XactAbort = jo.XactAbort;
                    Input.LockTimeoutSeconds = jo.LockTimeoutSeconds; Input.IsolationLevel = jo.IsolationLevel; Input.NotifyOnFailure = jo.NotifyOnFailure;
                }
            }
        }
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Connections = await _connections.ListAsync();
        Accounts = await _accounts.ListAsync();
        if (Input.JobType != JobType.Tsql && Input.RunAsAccountId is not null)
        {
            await CheckRunAsPasswordAsync();
            if (ProcessJobExecutor.RunAsLengthProblem(Input.ToModel()) is { } tooLong)
                ModelState.AddModelError(nameof(Input.Command), tooLong);
        }

        if (Input.JobType == JobType.Python && string.IsNullOrWhiteSpace(Input.InterpreterPath))
            ModelState.AddModelError(nameof(Input.InterpreterPath), "Every Python job requires its own venv interpreter path — no shared fallback.");
        if (Input.JobType == JobType.Tsql && Input.ConnectionId is null)
            ModelState.AddModelError(nameof(Input.ConnectionId), "T-SQL jobs require a target connection.");
        if (Input.JobType == JobType.Tsql && Input.SaveResults && !string.IsNullOrWhiteSpace(Input.CsvFolder)
            && CsvRules.FolderProblem(Input.CsvFolder, _results.CsvAllowedFolders, CsvRules.InstallFolder()) is { } folderProblem)
            ModelState.AddModelError(nameof(Input.CsvFolder), folderProblem);
        if (ModelState.IsValid && Input.JobType is JobType.PowerShell or JobType.Python or JobType.Cmd)
        {
            string? unsafeFiles;
            try { unsafeFiles = ProcessJobExecutor.TrustProblem(Input.ToModel()); }
            catch (Exception ex) { unsafeFiles = "The job's files could not be checked: " + ex.Message; }
            if (unsafeFiles is not null) ModelState.AddModelError(nameof(Input.Command), unsafeFiles);
        }
        if (Input.ScheduleType == ScheduleType.Interval &&
            (!int.TryParse(Input.ScheduleExpr, out var seconds) || seconds <= 0))
        {
            ModelState.AddModelError(nameof(Input.ScheduleExpr), "Interval schedules need a positive whole number of seconds.");
        }

        if (ModelState.IsValid)
        {
            // Reject a schedule that cannot be computed now, instead of saving a job that runs once and then
            // can never be rescheduled.
            try { SqlScheduler.Core.Scheduling.NextRunCalculator.ComputeNext(Input.ToModel(), DateTime.UtcNow); }
            catch (Exception ex) when (ex is FormatException or CronFormatException or NotSupportedException)
            {
                ModelState.AddModelError(nameof(Input.ScheduleExpr), ex.Message);
            }
        }

        // Catch typos now instead of at 3 a.m.: SET PARSEONLY on the job's own connection. Never blocks when the server cannot be reached.
        if (ModelState.IsValid && Input.JobType == JobType.Tsql && !Input.SkipSyntaxCheck && Input.ConnectionId is int checkCid)
        {
            var profile = await _connections.GetAsync(checkCid);
            if (profile is not null)
            {
                var opener = new ConnectionOpener(_protector, _accounts);
                await using var checkOn = opener.Create(profile, "SqlScheduler: syntax check");
                var issues = await TsqlSyntaxCheck.CheckAsync(checkOn, c => opener.OpenAsync(checkOn, profile, c), Input.Command, HttpContext.RequestAborted);
                if (issues is { Count: > 0 })
                    foreach (var i in issues)
                        ModelState.AddModelError(nameof(Input.Command), "Syntax error — " + i.Message + " (tick \"Skip the syntax check\" below to save anyway)");
            }
        }

        if (!ModelState.IsValid) return Page();

        var job = Input.ToModel();
        job.NextRunTime = NextRunCalculatorSafe(job);
        try
        {
            var savedId = await _jobs.SaveAsync(job);
            await _resultSettings.SaveAsync(new ResultSettings
            {
                JobId = savedId,
                SaveResults = Input.JobType == JobType.Tsql && Input.SaveResults,
                TargetConnectionId = Input.ResultTargetConnectionId,
                RetentionDays = Input.RetentionDays,
                MaxRows = Input.MaxRows,
                CsvFolder = string.IsNullOrWhiteSpace(Input.CsvFolder) ? null : Input.CsvFolder.Trim(),
                ReplaceEachRun = Input.ReplaceEachRun
            });
            await _jobOptions.SaveAsync(Input.ToOptions(savedId));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601)
        {
            // UQ_ScheduledJobs_Name: show it on the form instead of a generic error page
            ModelState.AddModelError(nameof(Input.Name), "A job with this name already exists — pick a different name.");
            return Page();
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 547)
        {
            // FK to SqlConnections: the connection was removed or never existed
            ModelState.AddModelError(nameof(Input.ConnectionId), "That connection no longer exists — choose another.");
            return Page();
        }
        catch (Exception ex) when (ex is RunAsAccountGoneException || ex is Microsoft.Data.SqlClient.SqlException { Number: 1205 })
        {
            // the account was replaced (new password, new id) or removed after its password was checked above: fail closed.
            // 1205: SQL Server chose this save as the deadlock victim against an account Replace; nothing was saved.
            Accounts = await _accounts.ListAsync();
            ModelState.AddModelError("Input.RunAsAccountId", "That account was changed or removed just now. Choose it again and type its password.");
            return Page();
        }
        return RedirectToPage("/Jobs/Index");
    }

    /// <summary>"Test run" button: runs the T-SQL once and returns the messages and the first rows of each result set. Saves nothing; by default inside a transaction that is rolled back.</summary>
    public async Task<IActionResult> OnPostTestAsync(bool rollback = true)
    {
        if (Input.JobType != JobType.Tsql || Input.ConnectionId is not int cid)
            return new JsonResult(new { ok = false, error = "Choose a connection first (test run is for T-SQL jobs)." });
        var profile = await _connections.GetAsync(cid);
        if (profile is null) return new JsonResult(new { ok = false, error = "That connection no longer exists." });
        var opener = new ConnectionOpener(_protector, _accounts);
        await using var connection = opener.Create(profile, "SqlScheduler: test run");
        var r = await TsqlPreview.RunAsync(connection, c => opener.OpenAsync(connection, profile, c), Input.Command,
            Input.ToOptions(0), rollback, maxRows: 20, timeoutSeconds: Math.Clamp(Input.TimeoutSeconds, 1, 600), HttpContext.RequestAborted);
        return new JsonResult(new
        {
            ok = r.Ok, error = r.Error is null ? null : ConnectionAdvice.Explain(profile.AuthMode, r.Error), messages = r.Messages, batches = r.BatchCount, rolledBack = r.RolledBack,
            sets = r.Sets.Select(x => new { columns = x.Columns, rows = x.Rows, truncated = x.Truncated, total = x.TotalRows })
        });
    }

    // INVARIANT: whoever decides what runs as a saved account must know that account's password. Asked on EVERY save of such a
    // job, because changing the command is as powerful as choosing the account.
    private async Task CheckRunAsPasswordAsync()
    {
        const string field = "Input.RunAsPassword";
        if (Input.RunAsAccountId is not int id || await _accounts.GetAsync(id) is not { } account)
        {
            ModelState.AddModelError("Input.RunAsAccountId", "Choose the account again, or run as the scheduler's own account.");
            return;
        }
        if (string.IsNullOrEmpty(Input.RunAsPassword))
        {
            ModelState.AddModelError(field, "Type that account's password.");
            return;
        }
        string userName, password;
        try
        {
            userName = _protector.Unprotect(account.EncryptedUserName);
            password = _protector.Unprotect(account.EncryptedPassword);
        }
        catch (Exception)
        {
            ModelState.AddModelError("Input.RunAsAccountId", "That account cannot be read. Save it again under Settings: Accounts.");
            return;
        }
        var key = AccountNames.GuessKey(userName);
        if (!await _accounts.TryReserveAttemptAsync(key))
            ModelState.AddModelError(field, "Too many wrong tries for this account. Wait 30 minutes.");
        else if (!AccountNames.PasswordMatches(Input.RunAsPassword, password))
        {
            await _accounts.MarkRefusedAsync(key);   // the try stays counted
            ModelState.AddModelError(field, "That is not the saved password for this account.");
        }
        else
            await _accounts.ReleaseAttemptAsync(key);
    }

    private static DateTime? NextRunCalculatorSafe(ScheduledJob job)
    {
        try { return SqlScheduler.Core.Scheduling.NextRunCalculator.ComputeNext(job, DateTime.UtcNow); }
        catch { return null; }
    }

    public class JobInput
    {
        public int JobId { get; set; }

        [Required, StringLength(200)]
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;

        public ScheduleType ScheduleType { get; set; } = ScheduleType.Interval;
        [Required]
        public string ScheduleExpr { get; set; } = "900";

        public JobType JobType { get; set; } = JobType.Tsql;

        [Required]
        public string Command { get; set; } = "";
        public string? Arguments { get; set; }
        public string? WorkingDirectory { get; set; }
        public string? InterpreterPath { get; set; }
        public int? ConnectionId { get; set; }
        public int? RunAsAccountId { get; set; }
        public string? RunAsPassword { get; set; }

        [Range(1, 86400)]
        public int TimeoutSeconds { get; set; } = 300;
        public OverlapPolicy OverlapPolicy { get; set; } = OverlapPolicy.Skip;

        // T-SQL only: keep the rows the batch returns (see Models/ResultSettings)
        public bool SaveResults { get; set; }
        public int? ResultTargetConnectionId { get; set; }
        [Range(0, 3650)]
        public int RetentionDays { get; set; } = 30;
        [Range(1, 10_000_000)]
        public int MaxRows { get; set; } = 100_000;
        public string? CsvFolder { get; set; }
        public bool ReplaceEachRun { get; set; }

        // T-SQL run options (dbo.JobOptions)
        [Range(0, 20)]
        public int RetryCount { get; set; }
        [Range(0, 3600)]
        public int RetryDelaySeconds { get; set; } = 10;
        public bool XactAbort { get; set; }
        [Range(0, 86400)]
        public int? LockTimeoutSeconds { get; set; }
        public byte IsolationLevel { get; set; }
        public bool NotifyOnFailure { get; set; }
        public bool SkipSyntaxCheck { get; set; }

        public JobOptions ToOptions(int jobId) => new()
        {
            JobId = jobId, RetryCount = JobType == JobType.Tsql ? RetryCount : 0, RetryDelaySeconds = RetryDelaySeconds,
            XactAbort = JobType == JobType.Tsql && XactAbort, LockTimeoutSeconds = JobType == JobType.Tsql ? LockTimeoutSeconds : null,
            IsolationLevel = JobType == JobType.Tsql ? IsolationLevel : (byte)0, NotifyOnFailure = NotifyOnFailure
        };

        public static JobInput FromModel(ScheduledJob j) => new()
        {
            JobId = j.JobId,
            Name = j.Name,
            Enabled = j.Enabled,
            ScheduleType = j.ScheduleType,
            ScheduleExpr = j.ScheduleExpr,
            JobType = j.JobType,
            Command = j.Command,
            Arguments = j.Arguments,
            WorkingDirectory = j.WorkingDirectory,
            InterpreterPath = j.InterpreterPath,
            ConnectionId = j.ConnectionId,
            RunAsAccountId = j.RunAsAccountId,
            TimeoutSeconds = j.TimeoutSeconds,
            OverlapPolicy = j.OverlapPolicy
        };

        public ScheduledJob ToModel() => new()
        {
            JobId = JobId,
            Name = Name,
            Enabled = Enabled,
            ScheduleType = ScheduleType,
            ScheduleExpr = ScheduleExpr,
            JobType = JobType,
            Command = Command,
            Arguments = Arguments,
            WorkingDirectory = WorkingDirectory,
            InterpreterPath = JobType == JobType.Python ? InterpreterPath : null,
            ConnectionId = JobType == JobType.Tsql ? ConnectionId : null,
            RunAsAccountId = JobType == JobType.Tsql ? null : RunAsAccountId,
            TimeoutSeconds = TimeoutSeconds,
            OverlapPolicy = OverlapPolicy
        };
    }
}
