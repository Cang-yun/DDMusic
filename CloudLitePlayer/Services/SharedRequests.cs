namespace CloudLitePlayer.Services;

// Used on the window dispatcher. Each subscriber can leave independently. Only the
// last waiter cancelling should tear down a worker shared with another caller.
internal sealed class SharedRequests<TKey, TValue> where TKey : notnull
{
    private sealed class Pending
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<TValue> Task = null!;
        public int Waiters;
    }
    private readonly Dictionary<TKey, Pending> _pending = [];

    public async Task<TValue> RunAsync(TKey key, Func<CancellationToken, Task<TValue>> start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_pending.TryGetValue(key, out var entry))
        {
            entry = new Pending();
            entry.Task = StartAsync(start, entry.Stop.Token);
            _pending.Add(key, entry);
        }
        entry.Waiters++;
        try { return await entry.Task.WaitAsync(ct); }
        finally
        {
            if (--entry.Waiters == 0)
            {
                _pending.Remove(key);
                if (!entry.Task.IsCompleted) entry.Stop.Cancel();
                entry.Stop.Dispose();
                if (entry.Task.IsFaulted) _ = entry.Task.Exception;
                else if (!entry.Task.IsCompleted)
                    _ = entry.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    private static async Task<TValue> StartAsync(Func<CancellationToken, Task<TValue>> start, CancellationToken ct) =>
        await start(ct);
}
