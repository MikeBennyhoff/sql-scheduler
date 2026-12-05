using Cronos;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Scheduling;

/// <summary>
/// Pure computation of a job's next run time from its schedule. No I/O, no clock
/// dependency beyond the passed-in <paramref name="nowUtc"/> — keeps this fully unit-testable.
/// </summary>
public static class NextRunCalculator
{
    public static DateTime ComputeNext(ScheduledJob job, DateTime nowUtc)
    {
        return job.ScheduleType switch
        {
            ScheduleType.Interval => ComputeInterval(job.ScheduleExpr, nowUtc),
            ScheduleType.DailyTime => ComputeDailyTime(job.ScheduleExpr, nowUtc),
            ScheduleType.Cron => ComputeCron(job.ScheduleExpr, nowUtc),
            _ => throw new NotSupportedException($"Unknown schedule type: {job.ScheduleType}")
        };
    }

    /// <summary>
    /// The next run after a run that started at <paramref name="startUtc"/> and ended at <paramref name="endUtc"/>.
    /// OverlapPolicy.Queue: when another run came due while this one was running (the schedule's next time after the start
    /// is at or before the end), it starts at once, at <paramref name="endUtc"/>. At most ONE is queued, however many came due:
    /// the run after that is computed from its own end again. Every other policy: the schedule's next time after the end.
    /// Nothing is queued after a run that did not end normally (<paramref name="endedNormally"/> false: timed out or cancelled),
    /// or a job that always times out would run back to back for ever.
    /// </summary>
    public static DateTime NextAfterRun(ScheduledJob job, DateTime startUtc, DateTime endUtc, bool endedNormally = true)
    {
        if (endedNormally && job.OverlapPolicy == OverlapPolicy.Queue && ComputeNext(job, startUtc) <= endUtc) return endUtc;
        return ComputeNext(job, endUtc);
    }

    private static DateTime ComputeCron(string scheduleExpr, DateTime nowUtc)
    {
        var cron = CronExpression.Parse(scheduleExpr);
        var next = cron.GetNextOccurrence(nowUtc, TimeZoneInfo.Utc);
        if (next is null)
            throw new FormatException($"Cron expression '{scheduleExpr}' has no future occurrence.");
        return next.Value;
    }

    private static DateTime ComputeInterval(string scheduleExpr, DateTime nowUtc)
    {
        if (!int.TryParse(scheduleExpr, out var seconds) || seconds <= 0)
            throw new FormatException($"Interval schedule expression must be a positive integer number of seconds, got '{scheduleExpr}'.");
        return nowUtc.AddSeconds(seconds);
    }

    private static DateTime ComputeDailyTime(string scheduleExpr, DateTime nowUtc)
    {
        if (!TimeSpan.TryParse(scheduleExpr, out var timeOfDay))
            throw new FormatException($"Daily-time schedule expression must be 'HH:mm' (or 'HH:mm:ss'), got '{scheduleExpr}'.");

        var candidate = nowUtc.Date + timeOfDay;
        return candidate > nowUtc ? candidate : candidate.AddDays(1);
    }
}
