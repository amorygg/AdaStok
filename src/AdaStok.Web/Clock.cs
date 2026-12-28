using AdaStok.Infrastructure.Stock;

namespace AdaStok.Web;

/// <summary>
/// Work that happens on time without a person. Every run starts from what the database says is due, so a restart or a
/// second copy of the app neither skips nor repeats anything.
/// </summary>
internal sealed class Clock(Reservations reservations, Checkups checkups, ILogger<Clock> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stopping) => Task.WhenAll(
        EveryAsync(TimeSpan.FromMinutes(1), "Late reservations were not released.", reservations.ReleaseExpiredAsync, stopping),
        EveryAsync(TimeSpan.FromMinutes(20), "Stock was not checked against its history.", checkups.RunDueAsync, stopping));

    private async Task EveryAsync(TimeSpan pause, string problem, Func<CancellationToken, Task> work, CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(pause);
        do
        {
            try { await work(stopping); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "{Problem} The next try is in {Minutes} minutes.", problem, pause.TotalMinutes); }
        }
        while (await timer.WaitForNextTickAsync(stopping));
    }
}
