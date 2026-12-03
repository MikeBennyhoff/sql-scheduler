using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

/// <summary>A result could not be saved (conflicting column type, size cap, bad folder...). The job is marked Failed with this message and nothing from the run is kept.</summary>
public sealed class ResultSaveException : Exception
{
    public ResultSaveException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed record SavedResultSet(int SetNo, string Table, long Rows, bool Capped, string? CsvFile);

/// <summary>
/// Writes a T-SQL job's result sets into real tables: one table per job per result set, named after the job, holding the columns the SELECT
/// returned plus RunId / RunTimeUtc. Kept in one transaction on the target, so a failed run saves nothing. Existing tables are extended (new
/// columns added, string columns widened); a column whose type changed incompatibly fails the run with a clear message instead of overwriting.
/// </summary>
public static class ResultWriter
{
    private const string SchemaName = "results";
    private const int BatchRows = 5000;

    // ---- naming -----------------------------------------------------------------------------------------------------

    /// <summary>Job name -> a safe table name: letters, digits and underscore only; never empty; at most 100 characters.</summary>
    public static string SanitizeName(string jobName)
    {
        var s = Regex.Replace(jobName ?? "", "[^A-Za-z0-9_]+", "_").Trim('_');
        if (s.Length == 0) s = "job";
        if (char.IsDigit(s[0])) s = "j_" + s;
        return s.Length > 100 ? s[..100] : s;
    }

    private static string Q(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
    private static string Full(string table) => Q(SchemaName) + "." + Q(table);

    // ---- column typing ----------------------------------------------------------------------------------------------

    private sealed record Col(string Name, string Base, int Len, int Prec, int Scale, string Sql, Type ClrType, bool AsText);

    private static Col MapColumn(DbColumn c, string name)
    {
        var t = (c.DataTypeName ?? "").ToLowerInvariant();
        var size = c.ColumnSize ?? 0;
        int prec = c.NumericPrecision ?? 0, scale = c.NumericScale ?? 0;
        var clr = c.DataType ?? typeof(object);
        switch (t)
        {
            case "bigint": case "int": case "smallint": case "tinyint": case "bit": case "float": case "real":
            case "money": case "smallmoney": case "date": case "datetime": case "smalldatetime": case "uniqueidentifier": case "xml":
                return new Col(name, t, 0, 0, 0, t, clr, false);
            case "decimal": case "numeric":
                if (prec <= 0) prec = 38;
                return new Col(name, "decimal", 0, prec, scale, $"decimal({prec},{scale})", clr, false);
            case "datetime2": case "datetimeoffset": case "time":
                if (scale is < 0 or > 7) scale = 7;
                return new Col(name, t, 0, 0, scale, $"{t}({scale})", clr, false);
            case "char": case "varchar":
                return size is <= 0 or > 8000 ? new Col(name, "varchar", -1, 0, 0, "varchar(max)", clr, false) : new Col(name, "varchar", size, 0, 0, $"varchar({size})", clr, false);
            case "nchar": case "nvarchar":
                return size is <= 0 or > 4000 ? new Col(name, "nvarchar", -1, 0, 0, "nvarchar(max)", clr, false) : new Col(name, "nvarchar", size, 0, 0, $"nvarchar({size})", clr, false);
            case "text": return new Col(name, "varchar", -1, 0, 0, "varchar(max)", clr, false);
            case "ntext": return new Col(name, "nvarchar", -1, 0, 0, "nvarchar(max)", clr, false);
            case "binary": case "varbinary":
                return size is <= 0 or > 8000 ? new Col(name, "varbinary", -1, 0, 0, "varbinary(max)", clr, false) : new Col(name, "varbinary", size, 0, 0, $"varbinary({size})", clr, false);
            case "image": return new Col(name, "varbinary", -1, 0, 0, "varbinary(max)", clr, false);
            case "timestamp": case "rowversion": return new Col(name, "binary", 8, 0, 0, "binary(8)", typeof(byte[]), false);
            case "sql_variant": return new Col(name, "sql_variant", 0, 0, 0, "sql_variant", typeof(object), false);
            default:
                // geography, geometry, hierarchyid, CLR types: keep their text form so the run still saves something readable
                return new Col(name, "nvarchar", -1, 0, 0, "nvarchar(max)", typeof(string), true);
        }
    }

    private static string ExistingSql(string type, int maxLen, int prec, int scale) => type switch
    {
        "decimal" or "numeric" => $"decimal({prec},{scale})",
        "datetime2" or "datetimeoffset" or "time" => $"{type}({scale})",
        "nvarchar" or "nchar" => maxLen == -1 ? "nvarchar(max)" : $"nvarchar({maxLen / 2})",
        "varchar" or "char" => maxLen == -1 ? "varchar(max)" : $"varchar({maxLen})",
        "varbinary" or "binary" => maxLen == -1 ? "varbinary(max)" : $"varbinary({maxLen})",
        _ => type
    };

    // ---- target preparation -----------------------------------------------------------------------------------------

    public static async Task EnsureCatalogAsync(SqlConnection conn, SqlTransaction? tx, CancellationToken ct)
    {
        const string sql = """
            IF SCHEMA_ID(N'results') IS NULL EXEC(N'CREATE SCHEMA results');
            IF OBJECT_ID(N'dbo.ResultTables') IS NULL
                CREATE TABLE dbo.ResultTables
                (
                    JobId       INT           NOT NULL,
                    SetNo       INT           NOT NULL,
                    TableName   SYSNAME       NOT NULL,
                    JobName     NVARCHAR(200) NOT NULL,
                    CreatedUtc  DATETIME2(3)  NOT NULL,
                    LastRunUtc  DATETIME2(3)  NULL,
                    LastRunId   BIGINT        NULL,
                    LastRows    BIGINT        NULL,
                    CONSTRAINT PK_ResultTables PRIMARY KEY (JobId, SetNo),
                    CONSTRAINT UQ_ResultTables_TableName UNIQUE (TableName)
                );
            """;
        await conn.ExecuteAsync(new CommandDefinition(sql, transaction: tx, cancellationToken: ct));
    }

    private static async Task<double> DatabaseGbAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
        => await conn.ExecuteScalarAsync<double>(new CommandDefinition(
            "SELECT ISNULL(SUM(CAST(size AS float)), 0) * 8.0 / 1024 / 1024 FROM sys.database_files WHERE type = 0", transaction: tx, cancellationToken: ct));

    private static async Task<string> TableNameForAsync(SqlConnection conn, SqlTransaction tx, ScheduledJob job, int setNo, CancellationToken ct)
    {
        var existing = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT TableName FROM dbo.ResultTables WHERE JobId = @JobId AND SetNo = @setNo", new { job.JobId, setNo }, tx, cancellationToken: ct));
        if (existing is not null) return existing;
        var name = SanitizeName(job.Name) + (setNo > 1 ? "_" + setNo : "");
        var taken = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @sch AND t.name = @name",
            new { sch = SchemaName, name }, tx, cancellationToken: ct)) > 0
            || await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.ResultTables WHERE TableName = @name", new { name }, tx, cancellationToken: ct)) > 0;
        if (taken) name = name + "_" + job.JobId;
        return name.Length > 120 ? name[..120] : name;
    }

    private static async Task PrepareTableAsync(SqlConnection conn, SqlTransaction tx, string table, IReadOnlyList<Col> cols, CancellationToken ct)
    {
        var full = Full(table);
        var existing = (await conn.QueryAsync<(string name, string type, int max_length, int precision, int scale)>(new CommandDefinition(
            "SELECT c.name, t.name AS type, c.max_length, c.precision, c.scale FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(@full)",
            new { full }, tx, cancellationToken: ct))).ToDictionary(r => r.name, StringComparer.OrdinalIgnoreCase);

        if (existing.Count == 0)
        {
            var sb = new StringBuilder($"CREATE TABLE {full} (RunId BIGINT NOT NULL, RunTimeUtc DATETIME2(3) NOT NULL");
            foreach (var c in cols) sb.Append($", {Q(c.Name)} {c.Sql} NULL");
            sb.Append(");");
            sb.Append($"CREATE INDEX {Q("IX_" + table + "_RunTimeUtc")} ON {full} (RunTimeUtc);");
            await conn.ExecuteAsync(new CommandDefinition(sb.ToString(), transaction: tx, cancellationToken: ct));
            return;
        }

        foreach (var c in cols)
        {
            if (!existing.TryGetValue(c.Name, out var e))
            {
                await conn.ExecuteAsync(new CommandDefinition($"ALTER TABLE {full} ADD {Q(c.Name)} {c.Sql} NULL;", transaction: tx, cancellationToken: ct));
                continue;
            }
            var have = ExistingSql(e.type, e.max_length, e.precision, e.scale);
            if (string.Equals(have, c.Sql, StringComparison.OrdinalIgnoreCase)) continue;
            var haveBase = e.type is "nchar" ? "nvarchar" : e.type is "char" ? "varchar" : e.type is "numeric" ? "decimal" : e.type is "binary" && c.Base == "varbinary" ? "varbinary" : e.type;
            if (haveBase != c.Base)
                throw new ResultSaveException($"Column [{c.Name}] changed type: the saved table {full} has {have} but this run returned {c.Sql}. Rename the column in the query, or drop/rename the saved table, and run again. Nothing from this run was saved.");

            switch (c.Base)
            {
                case "nvarchar" or "varchar" or "varbinary":
                {
                    var haveLen = e.max_length == -1 ? int.MaxValue : (c.Base == "nvarchar" ? e.max_length / 2 : e.max_length);
                    var wantLen = c.Len == -1 ? int.MaxValue : c.Len;
                    if (wantLen > haveLen)
                        await conn.ExecuteAsync(new CommandDefinition($"ALTER TABLE {full} ALTER COLUMN {Q(c.Name)} {c.Sql} NULL;", transaction: tx, cancellationToken: ct));
                    break;   // a shorter column fits the wider one already saved
                }
                case "decimal":
                    if (e.precision - e.scale < c.Prec - c.Scale || e.scale < c.Scale)
                        throw new ResultSaveException($"Column [{c.Name}] no longer fits: the saved table {full} has {have} but this run returned {c.Sql}. Nothing from this run was saved.");
                    break;
                // datetime2 / datetimeoffset / time with a different scale: the saved column is kept as it is
            }
        }
    }

    // ---- the save -----------------------------------------------------------------------------------------------------

    public static async Task<IReadOnlyList<SavedResultSet>> SaveAsync(
        SqlDataReader reader, ScheduledJob job, ResultSettings settings, SqlConnection target, SqlTransaction tx,
        DateTime runUtc, double maxDatabaseGb, int firstSetNo, CancellationToken ct, IReadOnlyList<string>? csvAllowedFolders = null)
    {
        var runId = job.RunId ?? runUtc.Ticks;
        var saved = new List<SavedResultSet>();
        var tempFiles = new List<(string temp, string final)>();
        var csvFolder = string.IsNullOrWhiteSpace(settings.CsvFolder) ? null : settings.CsvFolder.Trim();
        if (csvFolder is not null && CsvRules.FolderProblem(csvFolder, csvAllowedFolders, CsvRules.InstallFolder()) is { } folderProblem)
            throw new ResultSaveException(folderProblem);

        try
        {
            await EnsureCatalogAsync(target, tx, ct);
            var gb = await DatabaseGbAsync(target, tx, ct);
            if (gb >= maxDatabaseGb)
                throw new ResultSaveException($"The results database is {gb:0.0} GB, at or over its {maxDatabaseGb:0.#} GB limit. Delete old results or lower the retention days, then run again. Nothing from this run was saved.");

            var setNo = firstSetNo - 1;
            do
            {
                if (reader.FieldCount == 0) continue;
                setNo++;

                var schema = await reader.GetColumnSchemaAsync(ct);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RunId", "RunTimeUtc" };
                var cols = new List<Col>();
                for (var i = 0; i < schema.Count; i++)
                {
                    var n = string.IsNullOrWhiteSpace(schema[i].ColumnName) ? $"Column{i + 1}" : schema[i].ColumnName;
                    var unique = n; var k = 2;
                    while (!names.Add(unique)) unique = n + "_" + k++;
                    cols.Add(MapColumn(schema[i], unique));
                }

                var table = await TableNameForAsync(target, tx, job, setNo, ct);
                await PrepareTableAsync(target, tx, table, cols, ct);
                if (settings.ReplaceEachRun)
                    await target.ExecuteAsync(new CommandDefinition($"DELETE FROM {Full(table)}", transaction: tx, commandTimeout: 600, cancellationToken: ct));

                var dt = new DataTable();
                dt.Columns.Add("RunId", typeof(long));
                dt.Columns.Add("RunTimeUtc", typeof(DateTime));
                foreach (var c in cols) dt.Columns.Add(c.Name, c.AsText ? typeof(string) : (c.ClrType == typeof(object) ? typeof(object) : c.ClrType));

                StreamWriter? csv = null; string? csvTemp = null, csvFinal = null;
                if (csvFolder is not null)
                {
                    Directory.CreateDirectory(csvFolder);
                    csvFinal = Path.Combine(csvFolder, $"{SanitizeName(job.Name)}_{runUtc:yyyyMMdd_HHmmss}_{setNo}.csv");
                    csvTemp = csvFinal + ".tmp";
                    csv = new StreamWriter(csvTemp, false, new UTF8Encoding(true));
                    await csv.WriteLineAsync(string.Join(",", cols.Select(c => CsvRules.Cell(c.Name))));
                }

                long rows = 0; var capped = false;
                using var bulk = new SqlBulkCopy(target, SqlBulkCopyOptions.Default, tx) { DestinationTableName = Full(table), BulkCopyTimeout = 0, BatchSize = BatchRows };
                bulk.ColumnMappings.Add("RunId", "RunId"); bulk.ColumnMappings.Add("RunTimeUtc", "RunTimeUtc");
                foreach (var c in cols) bulk.ColumnMappings.Add(c.Name, c.Name);

                try
                {
                    while (await reader.ReadAsync(ct))
                    {
                        if (rows >= settings.MaxRows) { capped = true; break; }
                        var r = dt.NewRow();
                        r[0] = runId; r[1] = runUtc;
                        var csvVals = csv is null ? null : new string[cols.Count];
                        for (var i = 0; i < cols.Count; i++)
                        {
                            var v = reader.GetValue(i);
                            if (v is DBNull) { r[i + 2] = DBNull.Value; if (csvVals is not null) csvVals[i] = ""; continue; }
                            if (cols[i].AsText) v = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
                            r[i + 2] = v;
                            if (csvVals is not null) csvVals[i] = CsvRules.Cell(CsvText(v), v is string or char);
                        }
                        dt.Rows.Add(r);
                        if (csv is not null) await csv.WriteLineAsync(string.Join(",", csvVals!));
                        rows++;
                        if (dt.Rows.Count >= BatchRows)
                        {
                            await bulk.WriteToServerAsync(dt, ct); dt.Clear();
                            // a big result can pass the first check and still fill the database: look again every 50,000 rows
                            if (rows % (BatchRows * 10) == 0 && await DatabaseGbAsync(target, tx, ct) is var now && now >= maxDatabaseGb)
                                throw new ResultSaveException($"The results database reached {now:0.0} GB while saving (limit {maxDatabaseGb:0.#} GB). Nothing from this run was saved.");
                        }
                    }
                    if (dt.Rows.Count > 0) await bulk.WriteToServerAsync(dt, ct);
                }
                finally { csv?.Dispose(); }
                if (csvTemp is not null) tempFiles.Add((csvTemp, csvFinal!));

                await target.ExecuteAsync(new CommandDefinition("""
                    MERGE dbo.ResultTables AS t USING (SELECT @JobId AS JobId, @setNo AS SetNo) AS x ON t.JobId = x.JobId AND t.SetNo = x.SetNo
                    WHEN MATCHED THEN UPDATE SET JobName = @jobName, LastRunUtc = @runUtc, LastRunId = @runId, LastRows = @rows
                    WHEN NOT MATCHED THEN INSERT (JobId, SetNo, TableName, JobName, CreatedUtc, LastRunUtc, LastRunId, LastRows) VALUES (@JobId, @setNo, @table, @jobName, @runUtc, @runUtc, @runId, @rows);
                    """, new { job.JobId, setNo, table, jobName = job.Name, runUtc, runId, rows }, tx, cancellationToken: ct));
                saved.Add(new SavedResultSet(setNo, table, rows, capped, csvFinal));
            }
            while (await reader.NextResultAsync(ct));
        }
        catch
        {
            foreach (var (temp, _) in tempFiles) { try { File.Delete(temp); } catch { } }
            throw;
        }

        // the run is saved only once the caller commits; the CSVs are moved into place by Publish
        var pending = _pendingFiles.GetOrCreateValue(tx);
        pending.AddRange(tempFiles);
        return saved;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SqlTransaction, List<(string temp, string final)>> _pendingFiles = new();

    /// <summary>After the target transaction committed: move each CSV from its .tmp name to its final name.</summary>
    public static void PublishFiles(SqlTransaction tx)
    {
        if (!_pendingFiles.TryGetValue(tx, out var files)) return;
        foreach (var (temp, final) in files) File.Move(temp, final, overwrite: true);
        _pendingFiles.Remove(tx);
    }

    /// <summary>After a rollback: remove the .tmp CSVs.</summary>
    public static void DiscardFiles(SqlTransaction tx)
    {
        if (!_pendingFiles.TryGetValue(tx, out var files)) return;
        foreach (var (temp, _) in files) { try { File.Delete(temp); } catch { } }
        _pendingFiles.Remove(tx);
    }

    /// <summary>Delete rows older than the retention from every table this job has saved; returns rows deleted. 0 days = keep forever.</summary>
    public static async Task<long> PruneAsync(SqlConnection target, int jobId, int retentionDays, CancellationToken ct)
    {
        if (retentionDays <= 0) return 0;
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        long total = 0;
        var tables = await target.QueryAsync<string>(new CommandDefinition("SELECT TableName FROM dbo.ResultTables WHERE JobId = @jobId", new { jobId }, cancellationToken: ct));
        foreach (var t in tables)
        {
            int n;
            do
            {
                n = await target.ExecuteAsync(new CommandDefinition($"DELETE TOP (50000) FROM {Full(t)} WHERE RunTimeUtc < @cutoff", new { cutoff }, commandTimeout: 300, cancellationToken: ct));
                total += n;
            } while (n >= 50000);
        }
        return total;
    }

    private static string CsvText(object v) => v switch
    {
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
        byte[] b => "0x" + Convert.ToHexString(b),
        bool b => b ? "1" : "0",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };
}
