namespace SqlScheduler.Core.Models;

/// <summary>What to do when a job's next scheduled tick arrives while it is still running.</summary>
public enum OverlapPolicy
{
    Skip,
    Queue,
    RunAnyway
}
