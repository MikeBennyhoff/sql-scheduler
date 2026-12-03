using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public interface IJobOptionsRepository
{
    /// <summary>Creates dbo.JobOptions if it is missing. Idempotent; called at service and web start-up.</summary>
    Task EnsureSchemaAsync(CancellationToken ct = default);
    Task<JobOptions?> GetAsync(int jobId, CancellationToken ct = default);
    Task SaveAsync(JobOptions options, CancellationToken ct = default);
}
