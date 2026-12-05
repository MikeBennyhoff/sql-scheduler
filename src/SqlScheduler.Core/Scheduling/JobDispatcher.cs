using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Scheduling;

/// <summary>
/// One poll tick: find due jobs, claim each (skipping overlap per its policy), run it
/// through the matching executor, and always write history — a bad job must never
/// take down the poll loop. This is the piece the Worker Service's BackgroundService
/// calls on a timer; kept separate so it's unit-testable without a real timer/host.
/// </summary>
public sealed class JobDispatcher
{
    private readonly IJobRepository _jobs;
    private readonly IReadOnlyList<IJobExecutor> _executors;
    private readonly ILogger<JobDispatcher> _logger;
    private readonly IJobFailureNotifier? _notifier;
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    /// <summary>How long to push the next run out when a job's schedule cannot be computed.</summary>
    private static readonly TimeSpan BadScheduleRetry = TimeSpan.FromHours(1);

    /// <summary>How many jobs may run at once, over all jobs.</summary>
    public int MaxConcurrentJobs { get; }
    private readonly ConcurrentDictionary<int, int> _running = new();   // copies running per job
    private int _runningTotal;
    private readonly ConcurrentDictionary<int, DateTime> _saidStillRunning = new();   // job -> start of the run already logged as "still running"

    public JobDispatcher(IJobRepository jobs, IEnumerable<IJobExecutor> executors, ILogger<JobDispatcher> logger, IJobFailureNotifier? notifier = null, int maxConcurrentJobs = 8)
    {
        MaxConcurrentJobs = Math.Max(1, maxConcurrentJobs);
        _notifier = notifier;
        _jobs = jobs;
        _executors = executors.ToList();
        _logger = logger;
    }

    /// <summary>Call once at service start, before the first tick. See <see cref="IJobRepository.RecoverInterruptedAsync"/>.</summary>
    public Task RecoverAsync(DateTime nowUtc, CancellationToken ct = default) => _jobs.RecoverInterruptedAsync(nowUtc, ct);

    /// <summary>Waits for jobs started by earlier ticks (used on shutdown so their history/flags are written, and by tests).</summary>
    public async Task WaitForRunningJobsAsync(TimeSpan timeout)
    {
        var all = Task.WhenAll(_inFlight.Keys.ToArray());
        await Task.WhenAny(all, Task.Delay(timeout));
    }

    public async Task RunDueJobsAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        // longest waiting first: with a limit on jobs running at once, an unordered list lets the same busy jobs win every tick
        var due = (await _jobs.GetDueJobsAsync(nowUtc, ct)).OrderBy(j => j.NextRunTime ?? DateTime.MinValue).ThenBy(j => j.LastRunStart ?? DateTime.MinValue);
        foreach (var job in due)
        {
            if (job.IsRunning && job.OverlapPolicy == OverlapPolicy.Skip)
            {
                if (ShouldSayStillRunning(job))   // due on every tick while it runs: once per run is enough
                    _logger.LogInformation("Skipping job {JobName} (id {JobId}) — still running, overlap policy is Skip.", job.Name, job.JobId);
                continue;
            }

            if (Volatile.Read(ref _runningTotal) >= MaxConcurrentJobs)
            {
                _logger.LogWarning("{Limit} jobs are already running, so {JobName} (id {JobId}) waits for the next tick.", MaxConcurrentJobs, job.Name, job.JobId);
                break;
            }

            if (!await _jobs.TryClaimAsync(job.JobId, nowUtc, job.OverlapPolicy == OverlapPolicy.RunAnyway, ct))
            {
                // Queue: nothing to do here. When the running copy ends normally, NextRunCalculator.NextAfterRun sets the next run to
                // that moment if a run came due meanwhile. The job stays due every tick until then, so say it once per run.
                if (ShouldSayStillRunning(job))
                    _logger.LogInformation("Job {JobName} (id {JobId}) is already running (or was claimed this tick) — not started{Queued}.",
                        job.Name, job.JobId, job.OverlapPolicy == OverlapPolicy.Queue ? "; it runs again as soon as this run ends, unless it times out" : "");
                continue;
            }

            Interlocked.Increment(ref _runningTotal);
            _running.AddOrUpdate(job.JobId, 1, (_, n) => n + 1);
            if (job.OverlapPolicy == OverlapPolicy.RunAnyway)
            {
                try { await _jobs.SetNextRunAsync(job.JobId, NextRunCalculator.ComputeNext(job, nowUtc), ct); }
                catch (Exception ex) { _logger.LogError(ex, "Could not move the next run of job {JobName} (id {JobId}).", job.Name, job.JobId); }
            }

            // Fire-and-track: each job runs independently so one slow/stuck job never
            // blocks the rest of this tick's due jobs.
            var task = RunCountedAsync(job, ct);
            _inFlight[task] = 0;
            _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    /// <summary>True the first time a job is seen still running for this run (keyed on its start time); false on later ticks.</summary>
    private bool ShouldSayStillRunning(ScheduledJob job)
    {
        var start = job.LastRunStart ?? DateTime.MinValue;
        if (_saidStillRunning.TryGetValue(job.JobId, out var said) && said == start) return false;
        _saidStillRunning[job.JobId] = start;
        return true;
    }

    private async Task RunCountedAsync(ScheduledJob job, CancellationToken ct)
    {
        try { await RunOneAsync(job, ct); }
        finally { Interlocked.Decrement(ref _runningTotal); }
    }

    private async Task RunOneAsync(ScheduledJob job, CancellationToken ct)
    {
        // Everything after the claim must end in ReleaseAsync, whatever happens (database blip, bad
        // schedule, service shutting down) — otherwise the job stays IsRunning and an OverlapPolicy.Skip
        // job never runs again. Bookkeeping therefore uses CancellationToken.None, not the shutdown token.
        var startUtc = DateTime.UtcNow;
        long? historyId = null;
        JobExecutionResult result;
        try
        {
            historyId = await _jobs.AppendHistoryAsync(new JobHistoryEntry
            {
                JobId = job.JobId,
                StartTime = startUtc,
                Status = JobStatus.Running
            }, CancellationToken.None);

            job.RunId = historyId;
            var executor = _executors.FirstOrDefault(e => e.CanExecute(job.JobType));
            result = executor is null
                ? new JobExecutionResult(JobStatus.Failed, null, null, $"No executor registered for job type {job.JobType}.")
                : await executor.ExecuteAsync(job, ct);
        }
        catch (Exception ex)
        {
            // Executors are documented to never throw for job-side failures — this is a genuine
            // host-side bug (or the history insert failed), but it must not strand the job.
            _logger.LogError(ex, "Unexpected exception running job {JobName} (id {JobId}).", job.Name, job.JobId);
            result = new JobExecutionResult(JobStatus.Failed, null, null, $"Unhandled executor exception: {ex.Message}");
        }

        var endUtc = DateTime.UtcNow;

        if (historyId is not null)
        {
            try
            {
                await _jobs.CompleteHistoryAsync(historyId.Value, endUtc, result.Status, result.ExitCode, result.Output, result.ErrorMessage, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not write history for job {JobName} (id {JobId}); releasing the job anyway.", job.Name, job.JobId);
            }
        }

        // One alert when a job STARTS failing (its previous run was not a failure), never one per failed run.
        if (_notifier is not null && result.Status is JobStatus.Failed or JobStatus.TimedOut
            && job.LastStatus is not (JobStatus.Failed or JobStatus.TimedOut))
        {
            try { await _notifier.NotifyAsync(job, result, endUtc, CancellationToken.None); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not send the failure alert for job {JobName} (id {JobId}).", job.Name, job.JobId); }
        }

        // success or a plain failure; not a time-out, and not a run cut off because the service is stopping
        var endedNormally = result.Status is JobStatus.Success or JobStatus.Failed && !ct.IsCancellationRequested;

        DateTime nextRunUtc;
        try
        {
            nextRunUtc = NextRunCalculator.NextAfterRun(job, startUtc, endUtc, endedNormally);   // Queue: a run that came due meanwhile starts now
        }
        catch (Exception ex)
        {
            nextRunUtc = endUtc + BadScheduleRetry;
            _logger.LogError(ex, "Job {JobName} (id {JobId}) has a schedule that cannot be computed ('{Expr}'); retrying in {Retry}. Fix the schedule on the Jobs page.",
                job.Name, job.JobId, job.ScheduleExpr, BadScheduleRetry);
        }

        // only the last copy to finish may mark the job as no longer running
        if (_running.AddOrUpdate(job.JobId, 0, (_, n) => n - 1) > 0) return;

        try
        {
            await _jobs.ReleaseAsync(job.JobId, endUtc, result.Status, nextRunUtc, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Last resort: the next service start clears the flag (RecoverAsync).
            _logger.LogError(ex, "Could not release job {JobName} (id {JobId}); it will stay marked running until the service restarts.", job.Name, job.JobId);
            return;
        }

        _logger.LogInformation("Job {JobName} (id {JobId}) finished with status {Status}, next run {NextRun:u}.",
            job.Name, job.JobId, result.Status, nextRunUtc);
    }
}
