namespace SqlScheduler.Core.Models;

/// <summary>
/// One row in dbo.ScheduledJobs. A job is either a T-SQL batch (run against
/// <see cref="ConnectionId"/>) or a process launch (powershell/python/cmd).
/// </summary>
public sealed class ScheduledJob
{
    public int JobId { get; set; }
    public required string Name { get; set; }
    public bool Enabled { get; set; } = true;

    public ScheduleType ScheduleType { get; set; }
    /// <summary>Interval: seconds. DailyTime: "HH:mm". Cron: a 5-field cron expression.</summary>
    public required string ScheduleExpr { get; set; }

    public JobType JobType { get; set; }

    /// <summary>T-SQL batch text, script path (powershell/python), or raw command line (cmd).</summary>
    public required string Command { get; set; }
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }

    /// <summary>Required when JobType == Python; the venv's python.exe. Null for every other type.</summary>
    public string? InterpreterPath { get; set; }

    /// <summary>Required when JobType == Tsql; which registered connection to run against.</summary>
    public int? ConnectionId { get; set; }

    /// <summary>
    /// CMD, PowerShell and Python jobs: the saved Windows account to run as; null = the service's own account. A value that no
    /// longer matches an account (-1 after the account was replaced) makes the job fail: it is never run as the service instead.
    /// </summary>
    public int? RunAsAccountId { get; set; }

    public int TimeoutSeconds { get; set; } = 300;
    public OverlapPolicy OverlapPolicy { get; set; } = OverlapPolicy.Skip;

    public bool IsRunning { get; set; }
    public DateTime? LastRunStart { get; set; }
    public DateTime? LastRunEnd { get; set; }
    public DateTime? NextRunTime { get; set; }
    public JobStatus? LastStatus { get; set; }

    /// <summary>Runtime only (not stored): the history id of the run in progress, set by the dispatcher so an executor can stamp what it saves with the run it belongs to.</summary>
    public long? RunId { get; set; }
}
