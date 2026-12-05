using SqlScheduler.Core.Models;
using SqlScheduler.Core.Scheduling;
using SqlScheduler.Core.Security;
using Xunit;
using static SqlScheduler.Core.Security.AccountNames;

namespace SqlScheduler.Core.Tests;

/// <summary>Bug repros for review 2026-12-05 rows S1/SA3 (try limiter) and S4/SA4 (Queue overlap policy). Pure logic, no database.</summary>
public class ReviewS1S4Tests
{
    private static readonly DateTime T0 = new(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Plays the repository's statements: reserve (TryReserveAttemptAsync), then refused (MarkRefusedAsync) or worked
    /// (ReleaseAttemptAsync). A try turned away changes nothing.
    /// </summary>
    private sealed class Limiter
    {
        public int Failed;
        private DateTime? _lastUtc, _refusedUtc;

        /// <summary>A try still being made: reserved, no answer yet. False when it was turned away.</summary>
        public bool InFlight(DateTime now)
        {
            var verdict = TryDecision(Failed, _lastUtc, now);
            if (verdict == TryVerdict.Refuse) return false;
            Failed = verdict == TryVerdict.StartNewCount ? 1 : Failed + 1;
            if (Failed == 1) _refusedUtc = null;
            _lastUtc = now;
            return true;
        }

        /// <summary>A try with a wrong password.</summary>
        public bool Try(DateTime now)
        {
            if (!InFlight(now)) return false;
            _lastUtc = _refusedUtc = now;
            return true;
        }

        /// <summary>A try with a password that works.</summary>
        public bool Works(DateTime now)
        {
            if (!InFlight(now)) return false;
            Failed--;
            _lastUtc = _refusedUtc ?? _lastUtc;
            return true;
        }
    }

    [Fact]
    public void S1_pause_runs_from_the_last_try_not_the_first()
    {
        var limiter = new Limiter();
        Assert.True(limiter.Try(T0));                    // refused by the domain: count 1
        Assert.True(limiter.Try(T0.AddMinutes(1)));      // count 2
        Assert.True(limiter.Try(T0.AddMinutes(2)));      // count 3 = the maximum
        Assert.False(limiter.Try(T0.AddMinutes(3)));
        Assert.False(limiter.Try(T0.AddMinutes(30)));    // the old rule let this one through (30 min after the FIRST try)
        Assert.False(limiter.Try(T0.AddMinutes(31)));    // a refused try does not move the pause on
        Assert.True(limiter.Try(T0.AddMinutes(33)));     // 31 min after the last try: a new count
        Assert.Equal(1, limiter.Failed);
    }

    [Fact]
    public void SA3_a_sign_in_that_works_does_not_extend_an_old_failure()
    {
        var limiter = new Limiter();
        Assert.True(limiter.Try(T0));
        Assert.True(limiter.Try(T0.AddMinutes(1)));
        for (var m = 5; m <= 30; m += 5) Assert.True(limiter.Works(T0.AddMinutes(m)));
        Assert.Equal(2, limiter.Failed);                  // not cleared by success
        Assert.True(limiter.Works(T0.AddMinutes(31)));    // 30 min after the last refusal: the old count is over
        Assert.Equal(0, limiter.Failed);
    }

    [Fact]
    public void SA3_three_refusals_stay_blocked_until_30_minutes_after_the_last_one()
    {
        var limiter = new Limiter();
        Assert.True(limiter.Try(T0));
        Assert.True(limiter.Try(T0.AddMinutes(10)));
        Assert.True(limiter.Works(T0.AddMinutes(15)));
        Assert.True(limiter.Try(T0.AddMinutes(20)));
        Assert.False(limiter.Works(T0.AddMinutes(49)));
        Assert.True(limiter.Works(T0.AddMinutes(50)));
    }

    [Fact]
    public void SA3_tries_still_being_made_count()
    {
        var limiter = new Limiter();
        for (var i = 0; i < MaxFailedInARow; i++) Assert.True(limiter.InFlight(T0));
        Assert.False(limiter.InFlight(T0));
    }

    [Fact]
    public void S1_a_job_every_minute_never_gets_more_than_the_maximum_in_any_window()
    {
        var limiter = new Limiter();
        var allowed = new List<DateTime>();
        for (var m = 0; m < 240; m++)
            if (limiter.Try(T0.AddMinutes(m))) allowed.Add(T0.AddMinutes(m));
        foreach (var t in allowed)
            Assert.True(allowed.Count(x => x >= t && x < t + FailureWindow) <= MaxFailedInARow);
    }

    [Fact]
    public void S1_no_row_or_a_cleared_count_starts_again()
    {
        Assert.Equal(TryVerdict.StartNewCount, TryDecision(0, null, T0));
        Assert.Equal(TryVerdict.StartNewCount, TryDecision(0, T0, T0.AddSeconds(1)));
        Assert.Equal(TryVerdict.CountIt, TryDecision(MaxFailedInARow - 1, T0, T0.AddMinutes(29)));
        Assert.Equal(TryVerdict.Refuse, TryDecision(MaxFailedInARow, T0, T0.AddMinutes(29)));
    }

    private static ScheduledJob Every(int seconds, OverlapPolicy policy) => new()
    {
        Name = "s4", ScheduleType = ScheduleType.Interval, ScheduleExpr = seconds.ToString(), JobType = JobType.Cmd, Command = "x", OverlapPolicy = policy
    };

    [Fact]
    public void S4_queue_starts_the_run_that_came_due_as_soon_as_the_long_run_ends()
    {
        var job = Every(600, OverlapPolicy.Queue);                       // every 10 minutes
        var end = T0.AddMinutes(25);                                      // ran 25 minutes: two runs came due meanwhile
        Assert.Equal(end, NextRunCalculator.NextAfterRun(job, T0, end)); // ONE queued run, at once, not a backlog of two
    }

    [Fact]
    public void S4_queue_without_a_missed_run_keeps_the_normal_schedule()
    {
        var job = Every(600, OverlapPolicy.Queue);
        var end = T0.AddMinutes(4);
        Assert.Equal(end.AddMinutes(10), NextRunCalculator.NextAfterRun(job, T0, end));
    }

    [Fact]
    public void SA4_queue_keeps_the_normal_schedule_after_a_run_that_did_not_end_normally()
    {
        var job = Every(600, OverlapPolicy.Queue);
        var end = T0.AddMinutes(25);
        Assert.Equal(end.AddMinutes(10), NextRunCalculator.NextAfterRun(job, T0, end, endedNormally: false));
    }

    [Theory]
    [InlineData(OverlapPolicy.Skip)]
    [InlineData(OverlapPolicy.RunAnyway)]
    public void S4_other_policies_do_not_queue(OverlapPolicy policy)
    {
        var job = Every(600, policy);
        var end = T0.AddMinutes(25);
        Assert.Equal(end.AddMinutes(10), NextRunCalculator.NextAfterRun(job, T0, end));
    }
}
