namespace SqlScheduler.Core.Models;

/// <summary>One row in dbo.JobResultSettings — whether (and where) a T-SQL job's result sets are saved. No row = not saved (the default).</summary>
public sealed class ResultSettings
{
    public int JobId { get; set; }
    public bool SaveResults { get; set; }

    /// <summary>Null = the Results database on the scheduler's own SQL Express instance; otherwise a registered connection to save into.</summary>
    public int? TargetConnectionId { get; set; }

    /// <summary>Rows older than this many days are deleted after each run. 0 = keep forever.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Rows kept per result set per run; a bigger result is cut here and the run history says so.</summary>
    public int MaxRows { get; set; } = 100_000;

    /// <summary>False (default): every run is kept. True: the table is emptied and refilled each run, so it always holds only the latest answer.</summary>
    public bool ReplaceEachRun { get; set; }

    /// <summary>Optional: also write one CSV per result set per run into this folder (absolute path).</summary>
    public string? CsvFolder { get; set; }
}
