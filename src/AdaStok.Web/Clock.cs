using AdaStok.Infrastructure.Stock;

namespace AdaStok.Web;

/// <summary>
/// Gives back reserved goods whose last day passed. Every run starts from what the database says is late, so a
/// restart or a second copy of the app neither skips nor repeats anything.
/// </summary>
internal sealed class Clock(Reservations reservations, ILogger<Clock> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var minute = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try { await reservations.ReleaseExpiredAsync(stopping); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "Late reservations were not released. The next try is in one minute."); }
        }
        while (await minute.WaitForNextTickAsync(stopping));
    }
}
