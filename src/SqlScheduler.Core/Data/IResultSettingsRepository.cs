using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public interface IResultSettingsRepository
{
    /// <summary>Creates dbo.JobResultSettings in the scheduler database if it is missing. Idempotent; called at service and web start-up so an upgraded install needs no separate migration.</summary>
    Task EnsureSchemaAsync(CancellationToken ct = default);
    Task<ResultSettings?> GetAsync(int jobId, CancellationToken ct = default);
    Task SaveAsync(ResultSettings settings, CancellationToken ct = default);
}
