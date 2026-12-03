namespace SqlScheduler.Core.Data;

/// <summary>Connection string to the scheduler's OWN control database (ScheduledJobs/JobHistory/etc.) — distinct from any per-job target connection.</summary>
public sealed class SchedulerDbOptions
{
    public required string ConnectionString { get; set; }
}
