namespace SqlScheduler.Core.Models;

public enum TsqlIsolationLevel : byte { Default = 0, ReadUncommitted = 1, ReadCommitted = 2, RepeatableRead = 3, Snapshot = 4, Serializable = 5 }

/// <summary>One row in dbo.JobOptions: optional per-job behaviour. No row = every default (no retry, no alert, the target server's own session settings).</summary>
public sealed class JobOptions
{
    public int JobId { get; set; }

    /// <summary>T-SQL: how many extra attempts after a temporary error (deadlock, dropped connection). 0 = none.</summary>
    public int RetryCount { get; set; }
    public int RetryDelaySeconds { get; set; } = 10;

    /// <summary>T-SQL session settings applied before the batch runs.</summary>
    public bool XactAbort { get; set; }
    public int? LockTimeoutSeconds { get; set; }
    public byte IsolationLevel { get; set; }

    /// <summary>Any job type: send an email when the job newly fails or times out (needs SMTP configured on the service).</summary>
    public bool NotifyOnFailure { get; set; }
}
