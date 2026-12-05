using Microsoft.Extensions.Logging.Abstractions;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Scheduling;
using Xunit;

namespace SqlScheduler.Core.Tests;

public class JobDispatcherTests
{
    private sealed class FakeRepo : IJobRepository
    {
        public List<ScheduledJob> Jobs = new();
        public Dictionary<long, JobStatus> History = new();
        public int ReleaseCount;
        public DateTime? LastNext, LastEnd;
        public bool FailCompleteHistory;

        public Task<IReadOnlyList<ScheduledJob>> GetDueJobsAsync(DateTime nowUtc, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScheduledJob>>(
                Jobs.Where(j => j.Enabled && (j.NextRunTime is null || j.NextRunTime <= nowUtc)).ToList());
        public Task<IReadOnlyList<ScheduledJob>> ListAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScheduledJob>>(Jobs);
        public Task<int> SaveAsync(ScheduledJob job, CancellationToken ct = default) => Task.FromResult(job.JobId);
        public Task SetEnabledAsync(int jobId, bool enabled, CancellationToken ct = default) => Task.CompletedTask;
        public Task RunNowAsync(int jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<JobDeleteResult> DeleteAsync(int jobId, CancellationToken ct = default) => Task.FromResult(JobDeleteResult.NotFound);

        public Task<bool> TryClaimAsync(int jobId, DateTime startUtc, bool allowWhileRunning = false, CancellationToken ct = default)
        {
            var j = Jobs.Single(x => x.JobId == jobId);
            if (j.IsRunning && !allowWhileRunning) return Task.FromResult(false);
            j.IsRunning = true;
            return Task.FromResult(true);
        }

        public Task SetNextRunAsync(int jobId, DateTime nextRunUtc, CancellationToken ct = default)
        {
            Jobs.Single(x => x.JobId == jobId).NextRunTime = nextRunUtc;
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(int jobId, DateTime endUtc, JobStatus status, DateTime nextRunUtc, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var j = Jobs.Single(x => x.JobId == jobId);
            j.IsRunning = false; j.NextRunTime = nextRunUtc; j.LastStatus = status;
            ReleaseCount++; LastNext = nextRunUtc; LastEnd = endUtc;
            return Task.CompletedTask;
        }

        private long _id;
        public Task<long> AppendHistoryAsync(JobHistoryEntry entry, CancellationToken ct = default)
        {
            History[++_id] = entry.Status;
            return Task.FromResult(_id);
        }

        public Task CompleteHistoryAsync(long historyId, DateTime endUtc, JobStatus status, int? exitCode, string? output, string? error, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (FailCompleteHistory) throw new InvalidOperationException("db blip");
            History[historyId] = status;
            return Task.CompletedTask;
        }

        public Task RecoverInterruptedAsync(DateTime nowUtc, CancellationToken ct = default)
        {
            foreach (var j in Jobs) j.IsRunning = false;
            foreach (var k in History.Where(h => h.Value == JobStatus.Running).Select(h => h.Key).ToList()) History[k] = JobStatus.Failed;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeExecutor : IJobExecutor
    {
        public Func<ScheduledJob, CancellationToken, Task<JobExecutionResult>> Run =
            (_, _) => Task.FromResult(new JobExecutionResult(JobStatus.Success, 0, "ok", null));
        public int Calls;
        public bool CanExecute(JobType t) => true;
        public Task<JobExecutionResult> ExecuteAsync(ScheduledJob job, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Run(job, ct);
        }
    }

    private static ScheduledJob Job(string expr = "60", ScheduleType st = ScheduleType.Interval, OverlapPolicy op = OverlapPolicy.Skip) => new()
    {
        JobId = 1, Name = "j", ScheduleType = st, ScheduleExpr = expr, JobType = JobType.Cmd, Command = "x",
        OverlapPolicy = op, NextRunTime = DateTime.UtcNow.AddMinutes(-1)
    };

    private static async Task WaitUntil(Func<bool> cond, int ms = 3000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond() && DateTime.UtcNow < until) await Task.Delay(10);
    }

    private static (JobDispatcher d, FakeRepo r, FakeExecutor e) Make(ScheduledJob job)
    {
        var r = new FakeRepo { Jobs = { job } };
        var e = new FakeExecutor();
        return (new JobDispatcher(r, new[] { (IJobExecutor)e }, NullLogger<JobDispatcher>.Instance), r, e);
    }

    [Theory]
    [InlineData(JobStatus.Success, true)]
    [InlineData(JobStatus.Failed, true)]
    [InlineData(JobStatus.TimedOut, false)]
    public async Task Queue_runs_again_at_once_only_after_a_run_that_ended_normally(JobStatus status, bool queued)
    {
        var (d, r, e) = Make(Job("1", op: OverlapPolicy.Queue));
        e.Run = async (_, _) => { await Task.Delay(1200); return new JobExecutionResult(status, null, null, null); };   // longer than the 1s interval
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(queued ? r.LastEnd!.Value : r.LastEnd!.Value.AddSeconds(1), r.LastNext!.Value);
    }

    [Fact]
    public async Task Queue_does_not_run_again_at_once_after_a_cancelled_run()
    {
        var (d, r, e) = Make(Job("1", op: OverlapPolicy.Queue));
        using var stop = new CancellationTokenSource();
        e.Run = async (_, _) => { await Task.Delay(1200); stop.Cancel(); return new JobExecutionResult(JobStatus.Failed, null, null, "Interrupted"); };
        await d.RunDueJobsAsync(DateTime.UtcNow, stop.Token);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(r.LastEnd!.Value.AddSeconds(1), r.LastNext!.Value);
    }

    [Fact]
    public async Task NormalRun_ReleasesAndSchedulesNext()
    {
        var (d, r, _) = Make(Job());
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
        Assert.False(r.Jobs[0].IsRunning);
        Assert.Equal(JobStatus.Success, r.Jobs[0].LastStatus);
        Assert.True(r.LastNext > DateTime.UtcNow);
    }

    [Fact]
    public async Task BadScheduleExpression_DoesNotLeaveJobStuckOrImmediatelyDue()
    {
        var (d, r, _) = Make(Job("not a cron", ScheduleType.Cron));
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
        Assert.False(r.Jobs[0].IsRunning);
        Assert.True(r.Jobs[0].NextRunTime > DateTime.UtcNow, "must not be immediately due again");
    }

    [Fact]
    public async Task HistoryWriteFailure_DoesNotLeaveJobStuckRunning()
    {
        var (d, r, _) = Make(Job());
        r.FailCompleteHistory = true;
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
        Assert.False(r.Jobs[0].IsRunning);
    }

    [Fact]
    public async Task ServiceShutdownMidJob_StillReleasesTheJobAndClosesHistory()
    {
        var (d, r, e) = Make(Job());
        var started = new TaskCompletionSource();
        e.Run = async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return new JobExecutionResult(JobStatus.Failed, null, null, "cancelled");
        };
        using var cts = new CancellationTokenSource();
        await d.RunDueJobsAsync(DateTime.UtcNow, cts.Token);
        await started.Task;
        cts.Cancel();
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
        Assert.False(r.Jobs[0].IsRunning);
        Assert.DoesNotContain(r.History.Values, s => s == JobStatus.Running);
    }

    [Fact]
    public async Task RunAnyway_StartsASecondCopyWhileFirstIsStillRunning()
    {
        var job = Job(op: OverlapPolicy.RunAnyway);
        var (d, _, e) = Make(job);
        var gate = new TaskCompletionSource();
        e.Run = async (_, _) => { await gate.Task; return new JobExecutionResult(JobStatus.Success, 0, "", null); };
        await d.RunDueJobsAsync(DateTime.UtcNow);
        job.NextRunTime = DateTime.UtcNow.AddMinutes(-1);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await WaitUntil(() => e.Calls == 2, 1000);
        Assert.Equal(2, e.Calls);
        gate.SetResult();
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RunAnyway_DoesNotStartAgainBeforeItsNextScheduledTime()
    {
        var job = Job(op: OverlapPolicy.RunAnyway);
        var (d, _, e) = Make(job);
        var gate = new TaskCompletionSource();
        e.Run = async (_, _) => { await gate.Task; return new JobExecutionResult(JobStatus.Success, 0, "", null); };
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.RunDueJobsAsync(DateTime.UtcNow.AddSeconds(15));   // the next poll tick
        await Task.Delay(100);
        Assert.Equal(1, e.Calls);
        gate.SetResult();
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task NoMoreThanTheLimitRunAtOnce()
    {
        var r = new FakeRepo();
        for (var i = 1; i <= 3; i++) { var j = Job(); j.JobId = i; r.Jobs.Add(j); }
        var e = new FakeExecutor();
        var gate = new TaskCompletionSource();
        e.Run = async (_, _) => { await gate.Task; return new JobExecutionResult(JobStatus.Success, 0, "", null); };
        var d = new JobDispatcher(r, new[] { (IJobExecutor)e }, NullLogger<JobDispatcher>.Instance, maxConcurrentJobs: 2);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await WaitUntil(() => e.Calls == 2, 1000);
        Assert.Equal(2, e.Calls);
        Assert.False(r.Jobs[2].IsRunning);
        gate.SetResult();
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AtTheLimit_TheLongestWaitingJobStartsFirst()
    {
        var r = new FakeRepo();
        var newer = Job(); newer.JobId = 1; newer.NextRunTime = DateTime.UtcNow.AddSeconds(-5);
        var older = Job(); older.JobId = 2; older.NextRunTime = DateTime.UtcNow.AddMinutes(-10);
        r.Jobs.Add(newer); r.Jobs.Add(older);
        var e = new FakeExecutor();
        var gate = new TaskCompletionSource();
        e.Run = async (_, _) => { await gate.Task; return new JobExecutionResult(JobStatus.Success, 0, "", null); };
        var d = new JobDispatcher(r, new[] { (IJobExecutor)e }, NullLogger<JobDispatcher>.Instance, maxConcurrentJobs: 1);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        Assert.True(older.IsRunning);
        Assert.False(newer.IsRunning);
        gate.SetResult();
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Skip_DoesNotStartASecondCopy()
    {
        var job = Job(op: OverlapPolicy.Skip);
        var (d, _, e) = Make(job);
        var gate = new TaskCompletionSource();
        e.Run = async (_, _) => { await gate.Task; return new JobExecutionResult(JobStatus.Success, 0, "", null); };
        await d.RunDueJobsAsync(DateTime.UtcNow);
        job.NextRunTime = DateTime.UtcNow.AddMinutes(-1);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await Task.Delay(100);
        Assert.Equal(1, e.Calls);
        gate.SetResult();
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RecoverInterrupted_ClearsStaleRunningFlagsSoJobsRunAgain()
    {
        var job = Job();
        job.IsRunning = true;   // left behind by a crash or power cut
        var (d, _, e) = Make(job);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await Task.Delay(100);
        Assert.Equal(0, e.Calls);   // stuck forever without recovery
        await d.RecoverAsync(DateTime.UtcNow);
        await d.RunDueJobsAsync(DateTime.UtcNow);
        await d.WaitForRunningJobsAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, e.Calls);
    }
}
