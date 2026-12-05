using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// Runs a T-SQL job's script against its configured <see cref="ScheduledJob.ConnectionId"/>: GO-separated batches in order on one connection,
/// the job's session options, optional retry on temporary errors, and (opt-in) saving of the rows the script returns.
/// </summary>
public sealed class TsqlJobExecutor : IJobExecutor
{
    private readonly ISqlConnectionRepository _connections;
    private readonly ICredentialProtector _protector;
    private readonly IResultSettingsRepository? _resultSettings;
    private readonly ResultsDbOptions? _resultsDb;
    private readonly IJobOptionsRepository? _jobOptions;
    private readonly ConnectionOpener _opener;

    public TsqlJobExecutor(ISqlConnectionRepository connections, ICredentialProtector protector,
        IResultSettingsRepository? resultSettings = null, ResultsDbOptions? resultsDb = null, IJobOptionsRepository? jobOptions = null,
        RunAsAccountRepository? accounts = null)
    {
        _connections = connections;
        _protector = protector;
        _opener = new ConnectionOpener(protector, accounts);
        _resultSettings = resultSettings;
        _resultsDb = resultsDb;
        _jobOptions = jobOptions;
    }

    public bool CanExecute(JobType jobType) => jobType == JobType.Tsql;

    private sealed record Attempt(JobExecutionResult Result, bool Temporary, string? Reason);

    public async Task<JobExecutionResult> ExecuteAsync(ScheduledJob job, CancellationToken ct = default)
    {
        if (job.ConnectionId is null)
            return new JobExecutionResult(JobStatus.Failed, null, null, "T-SQL job has no ConnectionId configured.");

        var profile = await _connections.GetAsync(job.ConnectionId.Value, ct);
        if (profile is null)
            return new JobExecutionResult(JobStatus.Failed, null, null, $"Connection id {job.ConnectionId} not found.");

        var batches = SqlBatchSplitter.Split(job.Command);
        if (batches.Count == 0)
            return new JobExecutionResult(JobStatus.Failed, null, null, "The T-SQL job has no statements to run.");

        var options = _jobOptions is null ? null : await _jobOptions.GetAsync(job.JobId, ct);
        var settings = _resultSettings is null ? null : await SafeGetSettingsAsync(job.JobId, ct);
        var attempts = 1 + Math.Max(0, options?.RetryCount ?? 0);
        var messages = new OutputCapture();

        for (var n = 1; ; n++)
        {
            var a = await RunAttemptAsync(job, batches, profile, options, settings is { SaveResults: true } ? settings : null, messages, ct);
            if (a.Result.Status == JobStatus.Success || !a.Temporary || n >= attempts || ct.IsCancellationRequested) return a.Result;

            var delay = Math.Clamp(options?.RetryDelaySeconds ?? 10, 0, 3600);
            messages.Append($"Attempt {n} of {attempts} failed with a temporary error ({a.Reason}); trying again in {delay}s.\n");
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); } catch (OperationCanceledException) { return a.Result; }
        }
    }

    private async Task<Attempt> RunAttemptAsync(ScheduledJob job, IReadOnlyList<SqlBatch> batches, SqlConnectionProfile profile, JobOptions? options,
        ResultSettings? save, OutputCapture messages, CancellationToken ct)
    {
        await using var connection = _opener.Create(profile, TsqlSupport.ApplicationName(job));
        connection.InfoMessage += (_, e) => messages.Append(e.Message + "\n");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(job.TimeoutSeconds));

        SqlBatch? current = null; var batchNo = 0;
        try
        {
            await _opener.OpenAsync(connection, profile, timeoutCts.Token);
            var session = TsqlSupport.SessionSettings(options);
            if (session is not null)
            {
                await using var s = new SqlCommand(session, connection);
                await s.ExecuteNonQueryAsync(timeoutCts.Token);
            }

            if (save is not null)
            {
                await RunAndSaveAsync(job, batches, connection, save, messages, timeoutCts.Token, b => { current = b.batch; batchNo = b.no; });
                return new Attempt(new JobExecutionResult(JobStatus.Success, 0, messages.ToString(), null), false, null);
            }

            long rowsAffected = 0, rowsReturned = 0; var sets = 0; var anyAffected = false;
            for (var b = 0; b < batches.Count; b++)
            {
                current = batches[b]; batchNo = b + 1;
                for (var rep = 0; rep < batches[b].Repeat; rep++)
                {
                    await using var command = new SqlCommand(batches[b].Text, connection) { CommandTimeout = job.TimeoutSeconds };
                    await using var reader = await command.ExecuteReaderAsync(timeoutCts.Token);
                    do
                    {
                        if (reader.FieldCount == 0) continue;
                        sets++;
                        while (await reader.ReadAsync(timeoutCts.Token)) rowsReturned++;
                    } while (await reader.NextResultAsync(timeoutCts.Token));
                    if (reader.RecordsAffected >= 0) { rowsAffected += reader.RecordsAffected; anyAffected = true; }
                }
            }
            if (anyAffected) messages.Append($"({rowsAffected}) rows affected\n");
            if (sets > 0)
                messages.Append($"The script returned {rowsReturned:N0} row(s) in {sets} result set(s). They were not saved: tick \"Save the rows this batch returns\" on the job to keep them.\n");
            return new Attempt(new JobExecutionResult(JobStatus.Success, 0, messages.ToString(), null), false, null);
        }
        catch (InvalidOperationException ex) when (profile.AuthMode == SqlAuthMode.WindowsAccount && connection.State == System.Data.ConnectionState.Closed)
        {
            // the saved account could not be used: say why, and do not try again by itself
            return new Attempt(new JobExecutionResult(JobStatus.Failed, null, messages.ToString(), ex.Message), false, null);
        }
        catch (ResultSaveException ex)
        {
            return new Attempt(new JobExecutionResult(JobStatus.Failed, null, messages.ToString(), "Saving results failed: " + ex.Message), false, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Attempt(new JobExecutionResult(JobStatus.TimedOut, null, messages.ToString(), $"T-SQL batch exceeded its {job.TimeoutSeconds}s timeout."), false, null);
        }
        // SqlClient's own CommandTimeout (same value as the CTS above) can fire first (SqlException -2), and a cancelled in-flight command can also surface as a generic SqlException,
        // rather than an OperationCanceledException, so both need the same TimedOut mapping.
        catch (SqlException ex) when (ex.Number == -2 || (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested))
        {
            return new Attempt(new JobExecutionResult(JobStatus.TimedOut, null, messages.ToString(), $"T-SQL batch exceeded its {job.TimeoutSeconds}s timeout."), false, null);
        }
        catch (SqlException ex)
        {
            return new Attempt(new JobExecutionResult(JobStatus.Failed, ex.Number == 0 ? null : ex.Number, messages.ToString(), TsqlSupport.FormatSqlError(ex, current, batchNo, batches.Count)),
                TsqlSupport.IsTemporary(ex), $"error {ex.Number}");
        }
    }

    private async Task RunAndSaveAsync(ScheduledJob job, IReadOnlyList<SqlBatch> batches, SqlConnection connection, ResultSettings settings,
        OutputCapture messages, CancellationToken ct, Action<(SqlBatch batch, int no)> progress)
    {
        SqlConnectionProfile? targetProfile = null;
        SqlConnection target;
        if (settings.TargetConnectionId is int cid)
        {
            targetProfile = await _connections.GetAsync(cid, ct)
                ?? throw new ResultSaveException($"The connection chosen for saving results (id {cid}) no longer exists.");
            target = _opener.Create(targetProfile, TsqlSupport.ApplicationName(job) + " (results)");
        }
        else
        {
            target = new SqlConnection(_resultsDb?.ConnectionString
                ?? throw new ResultSaveException("No Results database is configured (ConnectionStrings:ResultsDb). Re-run the installer, or choose another connection to save into."));
        }

        var runUtc = DateTime.UtcNow;
        await using var disposeTarget = target;
        try
        {
            if (targetProfile is null) await target.OpenAsync(ct);
            else await _opener.OpenAsync(target, targetProfile, ct);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException) { throw new ResultSaveException($"Cannot open the results database: {ex.Message}", ex); }

        var tx = (SqlTransaction)await target.BeginTransactionAsync(ct);
        var saved = new List<SavedResultSet>();
        try
        {
            for (var b = 0; b < batches.Count; b++)
            {
                progress((batches[b], b + 1));
                for (var rep = 0; rep < batches[b].Repeat; rep++)
                {
                    await using var command = new SqlCommand(batches[b].Text, connection) { CommandTimeout = job.TimeoutSeconds };
                    await using var reader = await command.ExecuteReaderAsync(ct);   // errors in the job's own T-SQL surface as SqlException, handled by the caller
                    saved.AddRange(await ResultWriter.SaveAsync(reader, job, settings, target, tx, runUtc, _resultsDb?.MaxDatabaseGb ?? 8, saved.Count + 1, ct, _resultsDb?.CsvAllowedFolders));
                }
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            ResultWriter.DiscardFiles(tx);
            try { await tx.RollbackAsync(CancellationToken.None); } catch { /* already rolled back */ }
            throw;
        }

        ResultWriter.PublishFiles(tx);
        foreach (var s in saved)
            messages.Append($"Saved {s.Rows:N0} row(s) of result set {s.SetNo} to results.[{s.Table}] (run {job.RunId})"
                + (settings.TargetConnectionId is null ? " in the Results database" : "")
                + (settings.ReplaceEachRun ? ", replacing the previous run" : "")
                + (s.Capped ? $" - CUT at the {settings.MaxRows:N0}-row limit" : "") + (s.CsvFile is null ? "" : $"; CSV {s.CsvFile}") + "\n");
        if (saved.Count == 0) messages.Append("The job returned no result set, so nothing was saved.\n");

        try
        {
            var pruned = settings.ReplaceEachRun ? 0 : await ResultWriter.PruneAsync(target, job.JobId, settings.RetentionDays, ct);
            if (pruned > 0) messages.Append($"Removed {pruned:N0} saved row(s) older than {settings.RetentionDays} days.\n");
        }
        catch (SqlException ex) { messages.Append($"(Cleanup of old saved rows failed: {ex.Message})\n"); }
    }

    private async Task<ResultSettings?> SafeGetSettingsAsync(int jobId, CancellationToken ct)
    {
        try { return await _resultSettings!.GetAsync(jobId, ct); }
        catch (SqlException ex) when (ex.Number is 208 or 207) { return null; }   // settings table/column not created yet: the job runs without saving
    }
}
