namespace SqlScheduler.Core.Models;

public enum JobStatus
{
    Success,
    Failed,
    Running,
    Disabled,
    TimedOut
}
