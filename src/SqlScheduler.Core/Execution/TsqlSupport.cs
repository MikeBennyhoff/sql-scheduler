using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

/// <summary>Shared helpers for running T-SQL jobs: error text, temporary-error detection, session settings.</summary>
public static class TsqlSupport
{
    /// <summary>
    /// "Msg 8114, Level 16, State 5, Line 12 (script line 40, batch 2 of 3), procedure dbo.p: message" for every error the server returned,
    /// so a failed run says WHERE it failed, not just "a severe error occurred".
    /// </summary>
    public static string FormatSqlError(SqlException ex, SqlBatch? batch = null, int batchNo = 0, int batchCount = 0)
    {
        var sb = new StringBuilder();
        foreach (SqlError e in ex.Errors)
        {
            if (sb.Length > 0) sb.Append(" | ");
            sb.Append($"Msg {e.Number}, Level {e.Class}, State {e.State}");
            if (e.LineNumber > 0)
            {
                sb.Append($", Line {e.LineNumber}");
                var extra = new List<string>();
                if (batch is not null) extra.Add($"script line {batch.StartLine + e.LineNumber - 1}");
                if (batchCount > 1) extra.Add($"batch {batchNo} of {batchCount}");
                if (extra.Count > 0) sb.Append(" (" + string.Join(", ", extra) + ")");
            }
            if (!string.IsNullOrEmpty(e.Procedure)) sb.Append($", procedure {e.Procedure}");
            sb.Append(": ").Append(e.Message);
        }
        if (ex.Errors.Cast<SqlError>().Any(e => e.Number == 0 && e.Message.Contains("severe error", StringComparison.OrdinalIgnoreCase)))
            sb.Append("  [The server ended the batch without saying which statement. Use Test run on the job to find it; a statement that cannot run in this situation (for example reading the SQL Agent log while the Agent is stopped) is a common cause.]");
        if (sb.Length > OutputCapture.MaxChars) { sb.Length = OutputCapture.MaxChars; sb.Append(" … [truncated]"); }
        return sb.Length == 0 ? ex.Message : sb.ToString();
    }

    private static readonly HashSet<int> TemporaryErrors = new()
    {
        1205,                                   // deadlock victim
        -1, 2, 40, 53, 1225, 64, 121, 232, 233, 258, 10053, 10054, 10060, 10061, 10928, 10929, 11001,   // connection could not be made / was dropped
        40197, 40501, 40613, 49918, 49919, 49920                 // Azure SQL: service busy / failing over
    };

    /// <summary>A deadlock or a dropped connection: running the job again can succeed. A timeout (-2) and syntax / permission errors are not retried.</summary>
    public static bool IsTemporary(SqlException ex) => ex.Errors.Cast<SqlError>().Any(e => TemporaryErrors.Contains(e.Number)) || TemporaryErrors.Contains(ex.Number);

    /// <summary>The SET statements for a job's session options, or null when the job uses the server defaults.</summary>
    public static string? SessionSettings(JobOptions? o)
    {
        if (o is null) return null;
        var parts = new List<string>();
        if (o.XactAbort) parts.Add("SET XACT_ABORT ON;");
        if (o.LockTimeoutSeconds is int s and >= 0) parts.Add($"SET LOCK_TIMEOUT {(long)s * 1000};");
        var iso = (TsqlIsolationLevel)o.IsolationLevel switch
        {
            TsqlIsolationLevel.ReadUncommitted => "READ UNCOMMITTED",
            TsqlIsolationLevel.ReadCommitted => "READ COMMITTED",
            TsqlIsolationLevel.RepeatableRead => "REPEATABLE READ",
            TsqlIsolationLevel.Snapshot => "SNAPSHOT",
            TsqlIsolationLevel.Serializable => "SERIALIZABLE",
            _ => null
        };
        if (iso is not null) parts.Add($"SET TRANSACTION ISOLATION LEVEL {iso};");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    public static string ApplicationName(ScheduledJob job) => "SqlScheduler: " + job.Name;
}

public sealed record PreviewSet(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, bool Truncated, long TotalRows);
public sealed record PreviewResult(bool Ok, string? Error, string Messages, IReadOnlyList<PreviewSet> Sets, int BatchCount, bool RolledBack);

/// <summary>"Test run": executes a job's T-SQL once and returns the messages and the first rows of each result set, saving nothing. Optionally inside a transaction that is rolled back.</summary>
public static class TsqlPreview
{
    public static async Task<PreviewResult> RunAsync(string connectionString, string script, JobOptions? options, bool rollback, int maxRows, int timeoutSeconds, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return await RunAsync(connection, connection.OpenAsync, script, options, rollback, maxRows, timeoutSeconds, ct);
    }

    /// <param name="open">How to open <paramref name="conn"/>: a connection that signs in with a saved account is opened by <see cref="ConnectionOpener"/>.</param>
    public static async Task<PreviewResult> RunAsync(SqlConnection conn, Func<CancellationToken, Task> open, string script, JobOptions? options,
        bool rollback, int maxRows, int timeoutSeconds, CancellationToken ct)
    {
        var messages = new StringBuilder();
        var sets = new List<PreviewSet>();
        var batches = SqlBatchSplitter.Split(script);
        if (batches.Count == 0) return new PreviewResult(false, "The T-SQL is empty.", "", sets, 0, false);

        conn.InfoMessage += (_, e) => { if (messages.Length < OutputCapture.MaxChars) messages.AppendLine(e.Message); };
        SqlTransaction? tx = null;
        var rolledBack = false;
        try
        {
            await open(ct);
            var session = TsqlSupport.SessionSettings(options);
            if (session is not null) { await using var s = new SqlCommand(session, conn); await s.ExecuteNonQueryAsync(ct); }
            if (rollback) tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

            for (var b = 0; b < batches.Count; b++)
                for (var rep = 0; rep < batches[b].Repeat; rep++)
                {
                    await using var cmd = new SqlCommand(batches[b].Text, conn, tx) { CommandTimeout = timeoutSeconds };
                    try
                    {
                        await using var reader = await cmd.ExecuteReaderAsync(ct);
                        do
                        {
                            if (reader.FieldCount == 0) continue;
                            var cols = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i)).ToList();
                            var rows = new List<IReadOnlyList<string>>(); long total = 0;
                            while (await reader.ReadAsync(ct))
                            {
                                total++;
                                if (rows.Count < maxRows)
                                    rows.Add(Enumerable.Range(0, cols.Count).Select(i => reader.IsDBNull(i) ? "NULL" : Show(reader.GetValue(i))).ToList());
                            }
                            sets.Add(new PreviewSet(cols, rows, total > rows.Count, total));
                        } while (await reader.NextResultAsync(ct));
                    }
                    catch (SqlException ex)
                    {
                        return new PreviewResult(false, TsqlSupport.FormatSqlError(ex, batches[b], b + 1, batches.Count), messages.ToString(), sets, batches.Count, await TryRollback(tx));
                    }
                }
            rolledBack = await TryRollback(tx);
            return new PreviewResult(true, null, messages.ToString(), sets, batches.Count, rolledBack);
        }
        catch (SqlException ex)
        {
            return new PreviewResult(false, TsqlSupport.FormatSqlError(ex), messages.ToString(), sets, batches.Count, await TryRollback(tx));
        }
        catch (OperationCanceledException)
        {
            return new PreviewResult(false, "The test run was cancelled.", messages.ToString(), sets, batches.Count, await TryRollback(tx));
        }
        catch (InvalidOperationException ex) when (conn.State == ConnectionState.Closed)   // a saved account that cannot be used
        {
            return new PreviewResult(false, ex.Message, messages.ToString(), sets, batches.Count, false);
        }
    }

    private static async Task<bool> TryRollback(SqlTransaction? tx)
    {
        if (tx is null) return false;
        try { await tx.RollbackAsync(); return true; } catch { return true; /* the script ended or rolled back the transaction itself */ }
    }

    private static string Show(object v) => v switch
    {
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        byte[] b => "0x" + Convert.ToHexString(b),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };
}

public sealed record SyntaxIssue(string Message);

/// <summary>Checks a script's syntax on the server with SET PARSEONLY ON before it is saved: finds typos and bad statements, never runs anything. It does not check that tables or columns exist.</summary>
public static class TsqlSyntaxCheck
{
    /// <returns>Null when the connection could not be made (nothing was checked); otherwise the syntax errors found (empty = fine).</returns>
    public static async Task<IReadOnlyList<SyntaxIssue>?> CheckAsync(string connectionString, string script, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return await CheckAsync(connection, connection.OpenAsync, script, ct);
    }

    public static async Task<IReadOnlyList<SyntaxIssue>?> CheckAsync(SqlConnection conn, Func<CancellationToken, Task> open, string script, CancellationToken ct)
    {
        // SET PARSEONLY takes effect while the text is parsed, so a script that mentions it could switch the check off and run
        if (script.Contains("PARSEONLY", StringComparison.OrdinalIgnoreCase))
            return [new SyntaxIssue("The script mentions PARSEONLY, so it cannot be checked safely and was not sent to the server. Tick \"Skip the syntax check\" to save it unchecked.")];
        var batches = SqlBatchSplitter.Split(script);
        var issues = new List<SyntaxIssue>();
        try { await open(ct); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException) { return null; }
        await using (var on = new SqlCommand("SET PARSEONLY ON;", conn)) await on.ExecuteNonQueryAsync(ct);
        for (var b = 0; b < batches.Count; b++)
        {
            try { await using var cmd = new SqlCommand(batches[b].Text, conn); await cmd.ExecuteNonQueryAsync(ct); }
            catch (SqlException ex) { issues.Add(new SyntaxIssue(TsqlSupport.FormatSqlError(ex, batches[b], b + 1, batches.Count))); }
        }
        return issues;
    }
}
