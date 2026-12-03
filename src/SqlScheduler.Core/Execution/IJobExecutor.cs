using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// Runs one <see cref="ScheduledJob"/> to completion (or timeout) and returns the outcome.
/// Never throws for a job-side failure — a failed job is a normal <see cref="JobExecutionResult"/>
/// with Status=Failed, not an exception. Only truly unexpected host errors should throw.
/// </summary>
public interface IJobExecutor
{
    /// <summary>True if this executor handles the given job's <see cref="ScheduledJob.JobType"/>.</summary>
    bool CanExecute(JobType jobType);

    Task<JobExecutionResult> ExecuteAsync(ScheduledJob job, CancellationToken ct = default);
}
