using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Scheduling;

/// <summary>Told by the dispatcher when a job NEWLY fails or times out (its previous run did not). Implementations decide whether this job wants an alert and how to send it; they must not throw for delivery problems.</summary>
public interface IJobFailureNotifier
{
    Task NotifyAsync(ScheduledJob job, JobExecutionResult result, DateTime endUtc, CancellationToken ct = default);
}
