using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Data;

public sealed class SqlConnectionRepository : ISqlConnectionRepository
{
    private readonly SchedulerDbOptions _options;

    public SqlConnectionRepository(SchedulerDbOptions options) => _options = options;

    private SqlConnection Open() => new(_options.ConnectionString);

    /// <summary>Adds the certificate column to an older database. Connections that already exist keep trusting their server (DEFAULT 1).</summary>
    public static async Task EnsureSchemaAsync(SchedulerDbOptions options, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'dbo.SqlConnections') IS NOT NULL AND COL_LENGTH(N'dbo.SqlConnections', N'TrustServerCertificate') IS NULL
                ALTER TABLE dbo.SqlConnections ADD TrustServerCertificate BIT NOT NULL CONSTRAINT DF_SqlConnections_TrustServerCertificate DEFAULT 1;
            IF OBJECT_ID(N'dbo.SqlConnections') IS NOT NULL AND COL_LENGTH(N'dbo.SqlConnections', N'RunAsAccountId') IS NULL
                ALTER TABLE dbo.SqlConnections ADD RunAsAccountId INT NULL;
            """, cancellationToken: ct));
    }

    public async Task<ConnectionDeleteResult> DeleteAsync(int connectionId, CancellationToken ct = default)
    {
        using var conn = Open();
        var users = (await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT Name FROM dbo.ScheduledJobs WHERE ConnectionId = @connectionId ORDER BY Name", new { connectionId }, cancellationToken: ct))).ToList();
        if (users.Count > 0) return new ConnectionDeleteResult(ConnectionDeleteOutcome.InUse, users);
        try
        {
            var rows = await conn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.SqlConnections WHERE ConnectionId = @connectionId", new { connectionId }, cancellationToken: ct));
            return ConnectionDeleteResult.Of(rows > 0 ? ConnectionDeleteOutcome.Deleted : ConnectionDeleteOutcome.NotFound);
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            // a job started using it between the check and the delete
            var again = (await conn.QueryAsync<string>(new CommandDefinition("SELECT Name FROM dbo.ScheduledJobs WHERE ConnectionId = @connectionId ORDER BY Name", new { connectionId }, cancellationToken: ct))).ToList();
            return new ConnectionDeleteResult(ConnectionDeleteOutcome.InUse, again);
        }
    }

    public async Task<SqlConnectionProfile?> GetAsync(int connectionId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT ConnectionId, Name, ServerInstance, DatabaseName AS [Database], AuthMode, UserName,
                   EncryptedPassword, TrustServerCertificate, RunAsAccountId, LastTestedUtc, LastTestSucceeded, LastTestMessage
            FROM dbo.SqlConnections WHERE ConnectionId = @connectionId
            """;
        using var conn = Open();
        var row = await conn.QuerySingleOrDefaultAsync<ConnRow>(new CommandDefinition(sql, new { connectionId }, cancellationToken: ct));
        return row is null ? null : ConnRow.ToModel(row);
    }

    public async Task<IReadOnlyList<SqlConnectionProfile>> ListAsync(CancellationToken ct = default)
    {
        const string sql = """
            SELECT ConnectionId, Name, ServerInstance, DatabaseName AS [Database], AuthMode, UserName,
                   EncryptedPassword, TrustServerCertificate, RunAsAccountId, LastTestedUtc, LastTestSucceeded, LastTestMessage
            FROM dbo.SqlConnections ORDER BY Name
            """;
        using var conn = Open();
        var rows = await conn.QueryAsync<ConnRow>(new CommandDefinition(sql, cancellationToken: ct));
        return rows.Select(ConnRow.ToModel).ToList();
    }

    /// <summary>
    /// SQL that starts a transaction and ends the batch with <c>SELECT -1</c> when <c>@RunAsAccountId</c> names an account that
    /// no longer exists. INVARIANT: the page checked the password of THAT id; if Replace gave the account a new id meanwhile,
    /// saving the old id must fail, never land on the new password. UPDLOCK makes a Replace running now wait or finish first.
    /// </summary>
    internal const string BeginAndCheckRunAsAccount = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        IF @RunAsAccountId IS NOT NULL
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM dbo.RunAsAccounts WITH (UPDLOCK, HOLDLOCK) WHERE AccountId = @RunAsAccountId)
            BEGIN
                ROLLBACK;
                SELECT -1;
                RETURN;
            END
        END
        """;

    /// <exception cref="RunAsAccountGoneException">The chosen Run as account no longer exists (replaced or removed). Nothing saved.</exception>
    public async Task<int> SaveAsync(SqlConnectionProfile profile, CancellationToken ct = default)
    {
        using var conn = Open();
        if (profile.ConnectionId == 0)
        {
            const string insert = BeginAndCheckRunAsAccount + """

                INSERT INTO dbo.SqlConnections (Name, ServerInstance, DatabaseName, AuthMode, UserName, EncryptedPassword, TrustServerCertificate, RunAsAccountId)
                OUTPUT INSERTED.ConnectionId
                VALUES (@Name, @ServerInstance, @Database, @AuthMode, @UserName, @EncryptedPassword, @TrustServerCertificate, @RunAsAccountId);
                COMMIT;
                """;
            var id = await conn.ExecuteScalarAsync<int>(new CommandDefinition(insert, ConnRow.FromModel(profile), cancellationToken: ct));
            if (id == -1) throw new RunAsAccountGoneException(profile.RunAsAccountId ?? 0);
            return id;
        }

        const string update = BeginAndCheckRunAsAccount + """

            UPDATE dbo.SqlConnections SET
                Name = @Name, ServerInstance = @ServerInstance, DatabaseName = @Database,
                AuthMode = @AuthMode, UserName = @UserName, EncryptedPassword = @EncryptedPassword, TrustServerCertificate = @TrustServerCertificate, RunAsAccountId = @RunAsAccountId
            WHERE ConnectionId = @ConnectionId;
            COMMIT;
            SELECT 0;
            """;
        if (await conn.ExecuteScalarAsync<int>(new CommandDefinition(update, ConnRow.FromModel(profile), cancellationToken: ct)) == -1)
            throw new RunAsAccountGoneException(profile.RunAsAccountId ?? 0);
        return profile.ConnectionId;
    }

    public async Task RecordTestResultAsync(int connectionId, bool succeeded, string message, DateTime testedUtc, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE dbo.SqlConnections
            SET LastTestedUtc = @testedUtc, LastTestSucceeded = @succeeded, LastTestMessage = @message
            WHERE ConnectionId = @connectionId
            """;
        using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition(sql, new { connectionId, succeeded, message, testedUtc }, cancellationToken: ct));
    }

    private sealed class ConnRow
    {
        public int ConnectionId { get; set; }
        public string Name { get; set; } = "";
        public string ServerInstance { get; set; } = "";
        public string Database { get; set; } = "";
        public byte AuthMode { get; set; }
        public string? UserName { get; set; }
        public byte[]? EncryptedPassword { get; set; }
        public bool TrustServerCertificate { get; set; }
        public int? RunAsAccountId { get; set; }
        public DateTime? LastTestedUtc { get; set; }
        public bool? LastTestSucceeded { get; set; }
        public string? LastTestMessage { get; set; }

        public static SqlConnectionProfile ToModel(ConnRow r) => new()
        {
            ConnectionId = r.ConnectionId,
            Name = r.Name,
            ServerInstance = r.ServerInstance,
            Database = r.Database,
            AuthMode = (SqlAuthMode)r.AuthMode,
            UserName = r.UserName,
            EncryptedPassword = r.EncryptedPassword,
            TrustServerCertificate = r.TrustServerCertificate,
            RunAsAccountId = r.RunAsAccountId,
            LastTestedUtc = r.LastTestedUtc,
            LastTestSucceeded = r.LastTestSucceeded,
            LastTestMessage = r.LastTestMessage
        };

        public static object FromModel(SqlConnectionProfile p) => new
        {
            p.ConnectionId,
            p.Name,
            p.ServerInstance,
            p.Database,
            AuthMode = (byte)p.AuthMode,
            p.UserName,
            p.EncryptedPassword,
            p.TrustServerCertificate,
            p.RunAsAccountId
        };
    }
}
