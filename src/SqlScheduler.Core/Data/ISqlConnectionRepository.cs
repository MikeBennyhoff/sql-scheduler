using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public interface ISqlConnectionRepository
{
    Task<SqlConnectionProfile?> GetAsync(int connectionId, CancellationToken ct = default);
    Task<IReadOnlyList<SqlConnectionProfile>> ListAsync(CancellationToken ct = default);
    Task<int> SaveAsync(SqlConnectionProfile profile, CancellationToken ct = default);
    /// <summary>Deletes a connection unless a job still uses it; then nothing is deleted and the job names are returned.</summary>
    Task<ConnectionDeleteResult> DeleteAsync(int connectionId, CancellationToken ct = default);

    Task RecordTestResultAsync(int connectionId, bool succeeded, string message, DateTime testedUtc, CancellationToken ct = default);
}

public enum ConnectionDeleteOutcome { Deleted, NotFound, InUse }

public sealed record ConnectionDeleteResult(ConnectionDeleteOutcome Outcome, IReadOnlyList<string> UsedByJobs)
{
    public static ConnectionDeleteResult Of(ConnectionDeleteOutcome outcome) => new(outcome, Array.Empty<string>());
}
