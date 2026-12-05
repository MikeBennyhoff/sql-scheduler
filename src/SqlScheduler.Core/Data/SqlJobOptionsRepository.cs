using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public sealed class SqlJobOptionsRepository : IJobOptionsRepository
{
    private readonly SchedulerDbOptions _options;
    public SqlJobOptionsRepository(SchedulerDbOptions options) => _options = options;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        const string sql = """
            IF OBJECT_ID(N'dbo.JobOptions') IS NULL
                CREATE TABLE dbo.JobOptions
                (
                    JobId               INT NOT NULL PRIMARY KEY,
                    RetryCount          INT NOT NULL DEFAULT 0,
                    RetryDelaySeconds   INT NOT NULL DEFAULT 10,
                    XactAbort           BIT NOT NULL DEFAULT 0,
                    LockTimeoutSeconds  INT NULL,
                    IsolationLevel      TINYINT NOT NULL DEFAULT 0,
                    NotifyOnFailure     BIT NOT NULL DEFAULT 0
                );
            """;
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
        // jobs deleted here, so housekeeping removes only their saved results (not in 001-schema.sql: setup checks that list)
        await conn.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'dbo.DeletedJobs') IS NULL
                CREATE TABLE dbo.DeletedJobs (JobId INT NOT NULL, JobName NVARCHAR(200) NOT NULL, DeletedUtc DATETIME2(3) NOT NULL);
            -- earlier names of renamed jobs: saved results carry the name of the job's last run
            IF OBJECT_ID(N'dbo.JobPastNames') IS NULL
                CREATE TABLE dbo.JobPastNames (JobId INT NOT NULL, JobName NVARCHAR(200) NOT NULL);
            """, cancellationToken: ct));
    }

    public async Task<JobOptions?> GetAsync(int jobId, CancellationToken ct = default)
    {
        const string sql = "SELECT JobId, RetryCount, RetryDelaySeconds, XactAbort, LockTimeoutSeconds, IsolationLevel, NotifyOnFailure FROM dbo.JobOptions WHERE JobId = @jobId";
        await using var conn = new SqlConnection(_options.ConnectionString);
        try { return await conn.QuerySingleOrDefaultAsync<JobOptions>(new CommandDefinition(sql, new { jobId }, cancellationToken: ct)); }
        catch (SqlException ex) when (ex.Number == 208) { return null; }   // not created yet: every default
    }

    public async Task SaveAsync(JobOptions o, CancellationToken ct = default)
    {
        const string sql = """
            MERGE dbo.JobOptions AS t USING (SELECT @JobId AS JobId) AS x ON t.JobId = x.JobId
            WHEN MATCHED THEN UPDATE SET RetryCount = @RetryCount, RetryDelaySeconds = @RetryDelaySeconds, XactAbort = @XactAbort,
                 LockTimeoutSeconds = @LockTimeoutSeconds, IsolationLevel = @IsolationLevel, NotifyOnFailure = @NotifyOnFailure
            WHEN NOT MATCHED THEN INSERT (JobId, RetryCount, RetryDelaySeconds, XactAbort, LockTimeoutSeconds, IsolationLevel, NotifyOnFailure)
                 VALUES (@JobId, @RetryCount, @RetryDelaySeconds, @XactAbort, @LockTimeoutSeconds, @IsolationLevel, @NotifyOnFailure);
            """;
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.ExecuteAsync(new CommandDefinition(sql, o, cancellationToken: ct));
    }
}
