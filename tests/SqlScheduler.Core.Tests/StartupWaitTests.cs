using SqlScheduler.Core.Data;

namespace SqlScheduler.Core.Tests;

// Bug repro: after a reboot SQL Server was not ready, and the services never started.
public class StartupWaitTests
{
    [Fact]
    public async Task Repeats_until_the_database_answers()
    {
        var tries = 0;
        await StartupWait.UntilAsync(_ => ++tries < 3 ? throw new InvalidOperationException("not ready") : Task.CompletedTask,
            TimeSpan.FromSeconds(30), TimeSpan.Zero);
        Assert.Equal(3, tries);
    }

    [Fact]
    public async Task Gives_up_with_the_real_error_after_the_limit()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartupWait.UntilAsync(
            _ => throw new InvalidOperationException("login failed"), TimeSpan.Zero, TimeSpan.Zero));
        Assert.Equal("login failed", ex.Message);
    }
}
