using SqlScheduler.Core.Data;
using SqlScheduler.Core.Scheduling;

namespace SqlScheduler.Service;

/// <summary>
/// The service's only loop: poll on a fixed interval, dispatch due jobs, write a heartbeat.
/// Deliberately owns its own timing (PeriodicTimer) rather than relying on any OS-level
/// trigger — that's the whole point of not using Windows Task Scheduler.
/// </summary>
public sealed class SchedulerWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    private readonly JobDispatcher _dispatcher;
    private readonly HeartbeatWriter _heartbeat;
    private readonly ILogger<SchedulerWorker> _logger;
    private readonly Maintenance? _maintenance;
    private DateTime _nextMaintenanceUtc;
    private Task _housekeeping = Task.CompletedTask;

    public SchedulerWorker(JobDispatcher dispatcher, HeartbeatWriter heartbeat, ILogger<SchedulerWorker> logger, Maintenance? maintenance = null)
    {
        _maintenance = maintenance;
        _dispatcher = dispatcher;
        _heartbeat = heartbeat;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // This service is the only dispatcher: anything still flagged as running was cut off by a crash,
        // restart or power loss and would otherwise never run again.
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await _dispatcher.RecoverAsync(DateTime.UtcNow, stoppingToken); break; }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Start-up recovery failed (control database unreachable?); retrying in {Seconds}s.", PollInterval.TotalSeconds);
                try { await Task.Delay(PollInterval, stoppingToken); } catch (OperationCanceledException) { return; }
            }
        }

        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            var now = DateTime.UtcNow;
            try
            {
                await _heartbeat.TickAsync(now, stoppingToken);

                await _dispatcher.RunDueJobsAsync(now, stoppingToken);

                // Housekeeping runs beside the loop (one at a time): a long cleanup must not stop jobs from starting
                // or the heartbeat from ticking.
                if (_maintenance is not null && now >= _nextMaintenanceUtc && _housekeeping.IsCompleted)
                {
                    _nextMaintenanceUtc = now.AddHours(1);
                    _housekeeping = Task.Run(() => HousekeepAsync(stoppingToken), CancellationToken.None);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // A bad tick (e.g. control DB briefly unreachable) must not kill the service —
                // Windows service recovery only helps if the process actually crashes; a swallowed
                // exception here means we just try again next tick instead.
                _logger.LogError(ex, "Poll tick failed; will retry next tick.");
            }
        } while (await WaitForNextTickAsync(timer, stoppingToken));

        // Shutting down: give killed jobs a moment to write their history and release their flag.
        await _dispatcher.WaitForRunningJobsAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAny(_housekeeping, Task.Delay(TimeSpan.FromSeconds(5)));
    }

    private async Task HousekeepAsync(CancellationToken ct)
    {
        try { await _maintenance!.RunAsync(ct); }
        catch (Exception) when (ct.IsCancellationRequested) { /* stopping */ }
        catch (Exception ex) { _logger.LogError(ex, "Housekeeping failed; trying again in an hour."); }
    }

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
