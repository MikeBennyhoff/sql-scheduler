using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Data;

/// <summary>A stored Windows account. User name and password are held only as ciphertext (see <see cref="ICredentialProtector"/>).</summary>
public sealed class RunAsAccount
{
    public int AccountId { get; set; }
    public string Label { get; set; } = "";
    public byte[] EncryptedUserName { get; set; } = [];
    public byte[] EncryptedPassword { get; set; } = [];
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastTestUtc { get; set; }
    public string? LastTestBy { get; set; }
    public bool? LastTestOk { get; set; }
    public string? LastTestMessage { get; set; }
}

public sealed class RunAsAccountRepository(SchedulerDbOptions options)
{
    public static async Task EnsureSchemaAsync(SchedulerDbOptions options)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync("""
            IF OBJECT_ID(N'dbo.RunAsAccounts') IS NULL
            CREATE TABLE dbo.RunAsAccounts (
                AccountId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_RunAsAccounts PRIMARY KEY,
                Label NVARCHAR(100) NOT NULL CONSTRAINT UQ_RunAsAccounts_Label UNIQUE,
                EncryptedUserName VARBINARY(MAX) NOT NULL,
                EncryptedPassword VARBINARY(MAX) NOT NULL,
                CreatedBy NVARCHAR(256) NOT NULL,
                CreatedUtc DATETIME2(0) NOT NULL CONSTRAINT DF_RunAsAccounts_Created DEFAULT SYSUTCDATETIME(),
                LastTestUtc DATETIME2(0) NULL,
                LastTestBy NVARCHAR(256) NULL,
                LastTestOk BIT NULL,
                LastTestMessage NVARCHAR(2000) NULL);
            IF OBJECT_ID(N'dbo.ScheduledJobs') IS NOT NULL AND COL_LENGTH(N'dbo.ScheduledJobs', N'RunAsAccountId') IS NULL
                ALTER TABLE dbo.ScheduledJobs ADD RunAsAccountId INT NULL;
            IF OBJECT_ID(N'dbo.RunAsAttempts') IS NULL
            CREATE TABLE dbo.RunAsAttempts (
                UserKey BINARY(32) NOT NULL CONSTRAINT PK_RunAsAttempts PRIMARY KEY,
                Failed INT NOT NULL,
                LastUtc DATETIME2(0) NOT NULL,
                RefusedUtc DATETIME2(0) NULL);
            IF COL_LENGTH(N'dbo.RunAsAttempts', N'RefusedUtc') IS NULL
            BEGIN
                ALTER TABLE dbo.RunAsAttempts ADD RefusedUtc DATETIME2(0) NULL;
                -- counts kept from before the column: treat their last try as the refusal
                EXEC sp_executesql N'UPDATE dbo.RunAsAttempts SET RefusedUtc = LastUtc WHERE Failed > 0';
            END
            """);
    }

    public async Task<IReadOnlyList<RunAsAccount>> ListAsync()
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        return (await conn.QueryAsync<RunAsAccount>("SELECT * FROM dbo.RunAsAccounts ORDER BY Label")).ToList();
    }

    public async Task<RunAsAccount?> GetAsync(int accountId)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        return await conn.QuerySingleOrDefaultAsync<RunAsAccount>("SELECT * FROM dbo.RunAsAccounts WHERE AccountId = @accountId", new { accountId });
    }

    /// <summary>False when the name is already used and <paramref name="replace"/> was not asked for: nothing is overwritten by accident.</summary>
    public async Task<bool> SaveAsync(string label, byte[] userName, byte[] password, string by, bool replace)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        return await conn.ExecuteScalarAsync<int>("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @saved INT = 0;
            IF EXISTS (SELECT 1 FROM dbo.RunAsAccounts WITH (UPDLOCK, SERIALIZABLE) WHERE Label = @label)
            BEGIN
                IF @replace = 1
                BEGIN
                    -- INVARIANT: connections approved with the OLD password do not get the new one. Someone else may have set up an
                    -- account under this name and pointed a connection at their own machine. Each must be saved again.
                    DECLARE @oldId INT = (SELECT AccountId FROM dbo.RunAsAccounts WHERE Label = @label);
                    IF COL_LENGTH(N'dbo.SqlConnections', N'RunAsAccountId') IS NOT NULL
                        UPDATE dbo.SqlConnections SET RunAsAccountId = NULL WHERE RunAsAccountId = @oldId;
                    -- the same for jobs; -1 rather than NULL, because NULL would mean "run as the service's own account"
                    IF COL_LENGTH(N'dbo.ScheduledJobs', N'RunAsAccountId') IS NOT NULL
                        EXEC sp_executesql N'UPDATE dbo.ScheduledJobs SET RunAsAccountId = -1 WHERE RunAsAccountId = @id', N'@id INT', @id = @oldId;
                    -- INVARIANT: the new password gets a NEW id. A connection or job save that checked the OLD password while this
                    -- ran still carries the old id, which no longer exists, so its save is refused (see RunAsAccountGoneException).
                    DELETE dbo.RunAsAccounts WHERE AccountId = @oldId;
                    INSERT dbo.RunAsAccounts (Label, EncryptedUserName, EncryptedPassword, CreatedBy) VALUES (@label, @userName, @password, @by);
                    SET @saved = 1;
                END
            END
            ELSE
            BEGIN
                INSERT dbo.RunAsAccounts (Label, EncryptedUserName, EncryptedPassword, CreatedBy) VALUES (@label, @userName, @password, @by);
                SET @saved = 1;
            END
            COMMIT;
            SELECT @saved;
            """, new { label, userName, password, by, replace }) == 1;
    }

    public async Task DeleteAsync(int accountId)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync("DELETE FROM dbo.RunAsAccounts WHERE AccountId = @accountId", new { accountId });
    }

    /// <summary>
    /// Takes one try for this user BEFORE signing in, in one transaction, so quick or parallel clicks cannot get past the limit.
    /// False when the tries are used up: then refused until <see cref="AccountNames.FailureWindow"/> after the last refused password.
    /// Follow with <see cref="MarkRefusedAsync"/>, <see cref="ReleaseAttemptAsync"/> or <see cref="ClearAttemptsAsync"/>.
    /// </summary>
    public async Task<bool> TryReserveAttemptAsync(byte[] userKey)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        // UPDLOCK + SERIALIZABLE holds the row (or the gap where it would go) until commit, so parallel tries queue up here.
        var row = await conn.QuerySingleOrDefaultAsync<AttemptRow>(
            "SELECT Failed, LastUtc FROM dbo.RunAsAttempts WITH (UPDLOCK, SERIALIZABLE) WHERE UserKey = @userKey", new { userKey }, tx);
        var now = await conn.ExecuteScalarAsync<DateTime>("SELECT SYSUTCDATETIME()", transaction: tx);
        // INVARIANT: LastUtc is what the pause is measured from. A try being made sets it to now, so tries in flight count; a try
        // that was not refused puts it back to RefusedUtc (ReleaseAttemptAsync). A try this method turns away changes nothing.
        // A new count forgets RefusedUtc, which belonged to the old one.
        var verdict = AccountNames.TryDecision(row?.Failed ?? 0, row?.LastUtc, now);
        if (verdict == AccountNames.TryVerdict.Refuse)
        {
            await tx.CommitAsync();
            return false;
        }
        await conn.ExecuteAsync("""
            UPDATE dbo.RunAsAttempts SET Failed = @failed, LastUtc = @now, RefusedUtc = CASE WHEN @failed = 1 THEN NULL ELSE RefusedUtc END
            WHERE UserKey = @userKey;
            IF @@ROWCOUNT = 0 INSERT dbo.RunAsAttempts (UserKey, Failed, LastUtc) VALUES (@userKey, @failed, @now);
            """, new { userKey, failed = verdict == AccountNames.TryVerdict.StartNewCount ? 1 : row!.Failed + 1, now }, tx);
        await tx.CommitAsync();
        return true;
    }

    private sealed class AttemptRow
    {
        public int Failed { get; set; }
        public DateTime LastUtc { get; set; }
    }

    /// <summary>The password was refused: the try stays counted, and the pause runs from now.</summary>
    public async Task MarkRefusedAsync(byte[] userKey)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync("UPDATE dbo.RunAsAttempts SET LastUtc = SYSUTCDATETIME(), RefusedUtc = SYSUTCDATETIME() WHERE UserKey = @userKey", new { userKey });
    }

    /// <summary>The password worked: start counting again.</summary>
    public async Task ClearAttemptsAsync(byte[] userKey)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync("DELETE FROM dbo.RunAsAttempts WHERE UserKey = @userKey", new { userKey });
    }

    /// <summary>
    /// The try was not refused (it worked, or said nothing about the password: no domain controller, sign-in type not allowed):
    /// give it back, and measure the pause from the last refusal again, so this try does not make an old failure last longer.
    /// </summary>
    public async Task ReleaseAttemptAsync(byte[] userKey)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync("UPDATE dbo.RunAsAttempts SET Failed = Failed - 1, LastUtc = ISNULL(RefusedUtc, LastUtc) WHERE UserKey = @userKey AND Failed > 0", new { userKey });
    }

    public async Task RecordTestAsync(int accountId, bool ok, string message, string by)
    {
        await using var conn = new SqlConnection(options.ConnectionString);
        await conn.ExecuteAsync("""
            UPDATE dbo.RunAsAccounts SET LastTestUtc = SYSUTCDATETIME(), LastTestBy = @by, LastTestOk = @ok, LastTestMessage = LEFT(@message, 2000)
            WHERE AccountId = @accountId
            """, new { accountId, ok, message, by });
    }
}
