namespace AdaStok.Infrastructure;

/// <summary>
/// Large files are read and written by a few requests at a time in the whole app. The others wait without holding a
/// database connection, so scanning and selling keep theirs.
/// </summary>
internal static class HeavyWork
{
    private static readonly SemaphoreSlim Room = new(3);

    public static async Task<IDisposable> TakeTurnAsync(CancellationToken cancel)
    {
        await Room.WaitAsync(cancel);
        return new Turn();
    }

    private sealed class Turn : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Room.Release(); }
    }
}
