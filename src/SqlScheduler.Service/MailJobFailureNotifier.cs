using System.Net;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Scheduling;

namespace SqlScheduler.Service;

/// <summary>Emails through your own SMTP server (Smtp section of this service's appsettings) when a job that has "email me when it fails" ticked newly fails or times out.</summary>
public sealed class MailJobFailureNotifier : IJobFailureNotifier
{
    private readonly IJobOptionsRepository _options;
    private readonly IAlertMailSender _mail;
    private readonly ILogger<MailJobFailureNotifier> _log;
    private readonly bool _includeOutput;

    public MailJobFailureNotifier(IJobOptionsRepository options, IAlertMailSender mail, ILogger<MailJobFailureNotifier> log, IConfiguration config)
    {
        _includeOutput = config.GetValue("Smtp:IncludeJobOutput", true);   // false: only the job name, status and time leave the machine
        _options = options; _mail = mail; _log = log;
    }

    public async Task NotifyAsync(ScheduledJob job, JobExecutionResult result, DateTime endUtc, CancellationToken ct = default)
    {
        var o = await _options.GetAsync(job.JobId, ct);
        if (o is not { NotifyOnFailure: true }) return;

        var what = result.Status == JobStatus.TimedOut ? "timed out" : "failed";
        string H(string? s) => WebUtility.HtmlEncode(s ?? "");
        var body = $"<p>The scheduled job <b>{H(job.Name)}</b> {what} at {endUtc:yyyy-MM-dd HH:mm:ss} UTC.</p>" +
                   (_includeOutput ? $"<p><b>Error:</b> {H(result.ErrorMessage)}</p>" : "") +
                   (!_includeOutput || string.IsNullOrWhiteSpace(result.Output) ? "" : $"<p><b>Output:</b></p><pre>{H(result.Output)}</pre>") +
                   "<p>You get one email when a job starts failing, not one per failed run. The History page has the full run.</p>";
        var sent = await _mail.SendAsync($"[SqlScheduler] Job '{job.Name}' {what}", body, null, ct);
        if (!sent) _log.LogInformation("Job {Job} {What}, but no email was sent (SMTP not enabled, or no recipients).", job.Name, what);
    }
}
