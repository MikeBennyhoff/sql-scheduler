using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public sealed class SqlResultSettingsRepository : IResultSettingsRepository
{
    private readonly SchedulerDbOptions _options;
    public SqlResultSettingsRepository(SchedulerDbOptions options) => _options = options;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        const string sql = """
            IF OBJECT_ID(N'dbo.JobResultSettings') IS NULL
                CREATE TABLE dbo.JobResultSettings
                (
                    JobId               INT           NOT NULL PRIMARY KEY,
                    SaveResults         BIT           NOT NULL,
                    TargetConnectionId  INT           NULL,
                    RetentionDays       INT           NOT NULL DEFAULT 30,
                    MaxRows             INT           NOT NULL DEFAULT 100000,
                    CsvFolder           NVARCHAR(500) NULL,
                    ReplaceEachRun      BIT           NOT NULL DEFAULT 0
                );
            IF COL_LENGTH(N'dbo.JobResultSettings', N'ReplaceEachRun') IS NULL
                ALTER TABLE dbo.JobResultSettings ADD ReplaceEachRun BIT NOT NULL CONSTRAINT DF_JobResultSettings_ReplaceEachRun DEFAULT 0;
            """;
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
    }

    public async Task<ResultSettings?> GetAsync(int jobId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT JobId, SaveResults, TargetConnectionId, RetentionDays, MaxRows, CsvFolder, ReplaceEachRun
            FROM dbo.JobResultSettings WHERE JobId = @jobId
            """;
        await using var conn = new SqlConnection(_options.ConnectionString);
        return await conn.QuerySingleOrDefaultAsync<ResultSettings>(new CommandDefinition(sql, new { jobId }, cancellationToken: ct));
    }

    public async Task SaveAsync(ResultSettings s, CancellationToken ct = default)
    {
        const string sql = """
            MERGE dbo.JobResultSettings AS t
            USING (SELECT @JobId AS JobId) AS x ON t.JobId = x.JobId
            WHEN MATCHED THEN UPDATE SET SaveResults = @SaveResults, TargetConnectionId = @TargetConnectionId,
                 RetentionDays = @RetentionDays, MaxRows = @MaxRows, CsvFolder = @CsvFolder, ReplaceEachRun = @ReplaceEachRun
            WHEN NOT MATCHED THEN INSERT (JobId, SaveResults, TargetConnectionId, RetentionDays, MaxRows, CsvFolder, ReplaceEachRun)
                 VALUES (@JobId, @SaveResults, @TargetConnectionId, @RetentionDays, @MaxRows, @CsvFolder, @ReplaceEachRun);
            """;
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.ExecuteAsync(new CommandDefinition(sql, s, cancellationToken: ct));
    }
}
