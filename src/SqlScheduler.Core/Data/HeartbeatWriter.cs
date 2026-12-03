using Microsoft.Data.SqlClient;

namespace SqlScheduler.Core.Data;

/// <summary>
/// Updates dbo.SchedulerHeartbeat every poll tick. Exists specifically because Windows'
/// own "service is running" status can lie (a hung thread still reports Running) —
/// this timestamp is the independent, queryable liveness signal.
/// </summary>
public sealed class HeartbeatWriter
{
    private readonly SchedulerDbOptions _options;

    public HeartbeatWriter(SchedulerDbOptions options) => _options = options;

    public async Task TickAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        const string sql = "UPDATE dbo.SchedulerHeartbeat SET LastTickUtc = @now WHERE Id = 1";
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@now", nowUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>For the UI — how long ago the service last ticked. Null if the heartbeat row is somehow missing.</summary>
    public async Task<DateTime?> ReadLastTickAsync(CancellationToken ct = default)
    {
        const string sql = "SELECT LastTickUtc FROM dbo.SchedulerHeartbeat WHERE Id = 1";
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is DateTime dt ? dt : null;
    }
}
