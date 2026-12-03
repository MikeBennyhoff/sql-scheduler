namespace SqlScheduler.Core.Models;

/// <summary>One row in dbo.JobHistory — always written, even on failure or timeout.</summary>
public sealed class JobHistoryEntry
{
    public long HistoryId { get; set; }
    public int JobId { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public JobStatus Status { get; set; }
    public int? ExitCode { get; set; }
    /// <summary>Captured stdout (process types) or PRINT/InfoMessage output (tsql). Truncated to a size cap.</summary>
    public string? Output { get; set; }
    public string? ErrorMessage { get; set; }
}
