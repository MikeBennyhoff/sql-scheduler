using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public interface IJobRepository
{
    Task<IReadOnlyList<ScheduledJob>> GetDueJobsAsync(DateTime nowUtc, CancellationToken ct = default);
    Task<IReadOnlyList<ScheduledJob>> ListAllAsync(CancellationToken ct = default);
    Task<int> SaveAsync(ScheduledJob job, CancellationToken ct = default);
    Task SetEnabledAsync(int jobId, bool enabled, CancellationToken ct = default);

    /// <summary>UI "Run now" — sets NextRunTime to now so the next poll tick picks the job up. Does not run it inline; the dispatcher still owns execution.</summary>
    Task RunNowAsync(int jobId, CancellationToken ct = default);

    /// <summary>
    /// Deletes a job together with its run history, in one transaction. Refuses a job that is running right now
    /// (<see cref="JobDeleteResult.Running"/>): deleting it would strand the history row its run is about to write.
    /// </summary>
    Task<JobDeleteResult> DeleteAsync(int jobId, CancellationToken ct = default);

    /// <summary>Atomically claims a job for execution — sets IsRunning=1 — only if it wasn't already running. Returns false if another tick/instance beat us to it.</summary>
    /// <param name="allowWhileRunning">OverlapPolicy.RunAnyway: claim even though a previous copy is still running.</param>
    Task<bool> TryClaimAsync(int jobId, DateTime startUtc, bool allowWhileRunning = false, CancellationToken ct = default);

    /// <summary>Moves the next run on without ending the current one (OverlapPolicy.RunAnyway: otherwise the job stays due and starts again every tick).</summary>
    Task SetNextRunAsync(int jobId, DateTime nextRunUtc, CancellationToken ct = default);

    Task ReleaseAsync(int jobId, DateTime endUtc, JobStatus status, DateTime nextRunUtc, CancellationToken ct = default);

    Task<long> AppendHistoryAsync(JobHistoryEntry entry, CancellationToken ct = default);
    Task CompleteHistoryAsync(long historyId, DateTime endUtc, JobStatus status, int? exitCode, string? output, string? error, CancellationToken ct = default);

    /// <summary>
    /// Service start-up only: this service is the single dispatcher, so anything still marked running
    /// was interrupted by a crash, restart or power cut. Clears IsRunning (otherwise an OverlapPolicy.Skip
    /// job is never run again) and closes the dangling history rows as Failed.
    /// </summary>
    Task RecoverInterruptedAsync(DateTime nowUtc, CancellationToken ct = default);
}
