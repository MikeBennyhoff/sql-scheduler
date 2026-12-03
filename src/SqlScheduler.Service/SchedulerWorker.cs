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

    public SchedulerWorker(JobDispatcher dispatcher, HeartbeatWriter heartbeat, ILogger<SchedulerWorker> logger)
    {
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
    }

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
