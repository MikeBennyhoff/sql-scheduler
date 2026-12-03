using System.Data;
using Dapper;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;

namespace SqlScheduler.Web.Pages.Results;

/// <summary>Lists the tables saved in the Results database and shows the latest run of one of them. Read-only; only tables named in dbo.ResultTables can be opened.</summary>
public class IndexModel : PageModel
{
    private readonly ResultsDbOptions _results;
    public IndexModel(ResultsDbOptions results) => _results = results;

    public record Item(int JobId, int SetNo, string TableName, string JobName, DateTime? LastRunUtc, long? LastRunId, long? LastRows, long TotalRows);

    public IReadOnlyList<Item> Tables { get; private set; } = Array.Empty<Item>();
    public string? Selected { get; private set; }
    public DataTable? Preview { get; private set; }
    public long? PreviewRunId { get; private set; }
    public string? Message { get; private set; }

    public async Task OnGetAsync(string? table)
    {
        if (string.IsNullOrEmpty(_results.ConnectionString)) { Message = "No Results database is configured."; return; }
        try
        {
            await using var c = new SqlConnection(_results.ConnectionString);
            Tables = (await c.QueryAsync<Item>("""
                SELECT r.JobId, r.SetNo, r.TableName, r.JobName, r.LastRunUtc, r.LastRunId, r.LastRows,
                       ISNULL((SELECT SUM(p.row_count) FROM sys.dm_db_partition_stats p WHERE p.object_id = OBJECT_ID(N'results.' + QUOTENAME(r.TableName)) AND p.index_id IN (0, 1)), 0) AS TotalRows
                FROM dbo.ResultTables r ORDER BY r.JobName, r.SetNo
                """)).ToList();
            if (table is not null && Tables.Any(t => t.TableName == table))
            {
                Selected = table;
                var full = "results.[" + table.Replace("]", "]]") + "]";
                PreviewRunId = await c.ExecuteScalarAsync<long?>($"SELECT TOP 1 RunId FROM {full} ORDER BY RunTimeUtc DESC");
                Preview = new DataTable();
                using var reader = await c.ExecuteReaderAsync($"SELECT TOP 200 * FROM {full} WHERE RunId = @run ORDER BY (SELECT NULL)", new { run = PreviewRunId });
                Preview.Load(reader);
            }
        }
        catch (SqlException ex) when (ex.Number is 208 or 4060)
        {
            Message = ex.Number == 4060 ? "The Results database does not exist yet. Run the installer's upgrade step, or save results from a job to create it." : "Nothing has been saved yet.";
        }
    }
}
