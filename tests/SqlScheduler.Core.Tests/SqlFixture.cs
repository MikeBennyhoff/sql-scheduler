using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;
using Xunit;

namespace SqlScheduler.Core.Tests;

/// <summary>
/// Scratch databases on a real SQL Server, created once for all the T-SQL runner tests (CREATE DATABASE is slow on a container).
/// Set SQLSCHED_TEST_ADMIN_CONN to a SQL-login connection string with rights to create databases; without it every test passes vacuously.
/// </summary>
public sealed class SqlFixture : IAsyncLifetime
{
    public static readonly string? AdminConn = Environment.GetEnvironmentVariable("SQLSCHED_TEST_ADMIN_CONN");
    public string? Admin => AdminConn;
    public readonly string Tag = Guid.NewGuid().ToString("N")[..8];
    public string Src => "SchedTest_Src_" + Tag;
    public string Res => "SchedTest_Res_" + Tag;
    public string Ctl => "SchedTest_Ctl_" + Tag;
    public string CsvDir => Path.Combine(Path.GetTempPath(), "sqlsched-csv-" + Tag);

    public string Cs(string db) => new SqlConnectionStringBuilder(Admin!) { InitialCatalog = db, TrustServerCertificate = true, Encrypt = false }.ConnectionString;

    public sealed class PlainProtector : ICredentialProtector
    {
        public byte[] Protect(string plaintext) => System.Text.Encoding.UTF8.GetBytes(plaintext);
        public string Unprotect(byte[] ciphertext) => System.Text.Encoding.UTF8.GetString(ciphertext);
    }

    public sealed class FakeConnections(Dictionary<int, SqlConnectionProfile> profiles) : ISqlConnectionRepository
    {
        public Task<SqlConnectionProfile?> GetAsync(int connectionId, CancellationToken ct = default) => Task.FromResult(profiles.GetValueOrDefault(connectionId));
        public Task<IReadOnlyList<SqlConnectionProfile>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SqlConnectionProfile>>(profiles.Values.ToList());
        public Task<int> SaveAsync(SqlConnectionProfile profile, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ConnectionDeleteResult> DeleteAsync(int connectionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordTestResultAsync(int connectionId, bool succeeded, string message, DateTime testedUtc, CancellationToken ct = default) => Task.CompletedTask;
    }

    public SqlResultSettingsRepository Settings = null!;
    public SqlJobOptionsRepository Options = null!;
    public Dictionary<int, SqlConnectionProfile> Profiles = new();
    public SqlConnectionProfile SrcProfile => Profiles[1];

    public SqlConnectionProfile ProfileFor(string db, string? server = null)
    {
        var b = new SqlConnectionStringBuilder(Admin!);
        return new SqlConnectionProfile { ConnectionId = 1, Name = "src", ServerInstance = server ?? b.DataSource, Database = db, AuthMode = SqlAuthMode.SqlLogin, UserName = b.UserID, EncryptedPassword = new PlainProtector().Protect(b.Password) };
    }

    public TsqlJobExecutor NewExecutor(double maxGb = 8, int unreachableConnectionId = 0)
        => new(new FakeConnections(Profiles), new PlainProtector(), Settings, new ResultsDbOptions { ConnectionString = Cs(Res), MaxDatabaseGb = maxGb }, Options);

    public async Task InitializeAsync()
    {
        if (Admin is null) return;
        await using var m = new SqlConnection(Cs("master"));
        foreach (var db in new[] { Src, Res, Ctl }) await m.ExecuteAsync($"CREATE DATABASE [{db}]");
        await using (var s = new SqlConnection(Cs(Src)))
            await s.ExecuteAsync("""
                CREATE TABLE dbo.Address (Name nvarchar(100) NOT NULL, Address nvarchar(200) NULL, Phone varchar(20) NULL, Born date NULL, Balance decimal(12,2) NULL, Active bit NULL);
                INSERT dbo.Address VALUES (N'Ada, "Countess" Lovelace', N'12 Rue de l''Étoile', '555-0100', '1815-12-10', 1234.50, 1),
                                          (N'Grace Hopper', NULL, NULL, NULL, NULL, 0),
                                          (N'日本語 名前', N'東京', '555-0300', '2000-01-01', -7.25, NULL);
                CREATE TABLE dbo.LockA (Id int PRIMARY KEY, V int); INSERT dbo.LockA VALUES (1, 0);
                CREATE TABLE dbo.LockB (Id int PRIMARY KEY, V int); INSERT dbo.LockB VALUES (1, 0);
                CREATE TABLE dbo.Scratch (V int);
                """);

        // the real control schema, so the dispatcher / repository path can be exercised too
        var schemaPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "db", "001-schema.sql"));
        await using (var ctl = new SqlConnection(Cs(Ctl)))
            foreach (var batch in Regex.Split(File.ReadAllText(schemaPath), @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase).Where(x => x.Trim().Length > 0))
                await ctl.ExecuteAsync(batch);
        var opts = new SchedulerDbOptions { ConnectionString = Cs(Ctl) };
        Settings = new SqlResultSettingsRepository(opts);
        Options = new SqlJobOptionsRepository(opts);
        await Settings.EnsureSchemaAsync(); await Settings.EnsureSchemaAsync();   // idempotent
        await Options.EnsureSchemaAsync(); await Options.EnsureSchemaAsync();
        Profiles[1] = ProfileFor(Src);
    }

    public async Task DisposeAsync()
    {
        if (Admin is null) return;
        await using var m = new SqlConnection(Cs("master"));
        foreach (var db in new[] { Src, Res, Ctl })
            await m.ExecuteAsync($"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END");
        if (Directory.Exists(CsvDir)) Directory.Delete(CsvDir, true);
    }
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlFixture> { }
