using SqlScheduler.Core.Models;
using SqlScheduler.Core.Scheduling;
using Xunit;

namespace SqlScheduler.Core.Tests;

public class NextRunCalculatorTests
{
    private static ScheduledJob MakeJob(ScheduleType type, string expr) => new()
    {
        Name = "test",
        ScheduleType = type,
        ScheduleExpr = expr,
        JobType = JobType.Cmd,
        Command = "echo hi"
    };

    [Fact]
    public void Interval_AddsSecondsToNow()
    {
        var now = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var job = MakeJob(ScheduleType.Interval, "900");

        var next = NextRunCalculator.ComputeNext(job, now);

        Assert.Equal(now.AddSeconds(900), next);
    }

    [Fact]
    public void Interval_RejectsNonPositive()
    {
        var job = MakeJob(ScheduleType.Interval, "0");
        Assert.Throws<FormatException>(() => NextRunCalculator.ComputeNext(job, DateTime.UtcNow));
    }

    [Fact]
    public void DailyTime_BeforeTimeToday_ReturnsToday()
    {
        var now = new DateTime(2026, 3, 5, 1, 0, 0, DateTimeKind.Utc);
        var job = MakeJob(ScheduleType.DailyTime, "02:00");

        var next = NextRunCalculator.ComputeNext(job, now);

        Assert.Equal(new DateTime(2026, 3, 5, 2, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void DailyTime_AfterTimeToday_RollsToTomorrow()
    {
        var now = new DateTime(2026, 3, 5, 3, 0, 0, DateTimeKind.Utc);
        var job = MakeJob(ScheduleType.DailyTime, "02:00");

        var next = NextRunCalculator.ComputeNext(job, now);

        Assert.Equal(new DateTime(2026, 3, 6, 2, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void Cron_EveryFifteenMinutes_LandsOnNextQuarterHour()
    {
        var now = new DateTime(2026, 3, 5, 10, 4, 0, DateTimeKind.Utc);
        var job = MakeJob(ScheduleType.Cron, "*/15 * * * *");

        var next = NextRunCalculator.ComputeNext(job, now);

        Assert.Equal(new DateTime(2026, 3, 5, 10, 15, 0, DateTimeKind.Utc), next);
    }
}
