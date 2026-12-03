using Dapper;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Web.Pages.History;

public class IndexModel : PageModel
{
    private readonly SchedulerDbOptions _options;

    public IndexModel(SchedulerDbOptions options) => _options = options;

    public IReadOnlyList<Row> Entries { get; private set; } = Array.Empty<Row>();

    public sealed record Row(long HistoryId, int JobId, string JobName, JobType JobType, DateTime StartTime,
        DateTime? EndTime, JobStatus Status, int? ExitCode, string? Output, string? ErrorMessage);

    public async Task OnGetAsync()
    {
        const string sql = """
            SELECT TOP 100 h.HistoryId, h.JobId, j.Name AS JobName, j.JobType, h.StartTime, h.EndTime,
                   h.Status, h.ExitCode, h.Output, h.ErrorMessage
            FROM dbo.JobHistory h
            JOIN dbo.ScheduledJobs j ON j.JobId = h.JobId
            ORDER BY h.StartTime DESC
            """;
        using var conn = new SqlConnection(_options.ConnectionString);
        var rows = await conn.QueryAsync<RawRow>(sql);
        Entries = rows.Select(r => new Row(r.HistoryId, r.JobId, r.JobName, (JobType)r.JobType, r.StartTime,
            r.EndTime, (JobStatus)r.Status, r.ExitCode, r.Output, r.ErrorMessage)).ToList();
    }

    private sealed class RawRow
    {
        public long HistoryId { get; set; }
        public int JobId { get; set; }
        public string JobName { get; set; } = "";
        public byte JobType { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public byte Status { get; set; }
        public int? ExitCode { get; set; }
        public string? Output { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
