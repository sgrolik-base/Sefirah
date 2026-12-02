namespace Sefirah.Platforms.Windows.Calling;

// Owns one subscription at a time. Recovery has a lifetime budget, including failed starts.
internal sealed class WatcherRecovery<T> where T : class
{
    private readonly Func<Task<T>> create;
    private readonly Action<T> subscribe, unsubscribe, start;
    private readonly Func<T, Task> recovered;
    private readonly Action<Exception> onError;
    private readonly int maxRecoveries;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private T? current;
    private int recoveries;
    private bool initialized;

    public WatcherRecovery(Func<Task<T>> create, Action<T> subscribe, Action<T> unsubscribe,
        Action<T> start, Func<T, Task> recovered, Action<Exception> onError, int maxRecoveries)
    {
        this.create = create; this.subscribe = subscribe; this.unsubscribe = unsubscribe;
        this.start = start; this.recovered = recovered; this.onError = onError;
        this.maxRecoveries = maxRecoveries;
    }

    public bool IsCurrent(T watcher) { lock (sync) return ReferenceEquals(current, watcher); }
    public T? Snapshot { get { lock (sync) return current; } }
    public bool RunIfCurrent(T? watcher, Action action)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current, watcher)) return false;
            action();
            return true;
        }
    }

    public async Task StartAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (initialized) return;
            initialized = true;
            if (!await TryStartAsync()) await RecoverAsync();
        }
        finally { gate.Release(); }
    }

    public async Task StoppedAsync(T watcher, Action? invalidated = null)
    {
        await gate.WaitAsync();
        try
        {
            lock (sync)
            {
                if (!ReferenceEquals(current, watcher)) return;
                current = null;
                invalidated?.Invoke();
            }
            unsubscribe(watcher);
            await RecoverAsync();
        }
        finally { gate.Release(); }
    }

    private async Task RecoverAsync()
    {
        while (recoveries < maxRecoveries)
        {
            recoveries++;
            if (await TryStartAsync()) return;
        }
    }

    private async Task<bool> TryStartAsync()
    {
        T? watcher = null;
        try
        {
            watcher = await create();
            subscribe(watcher);
            lock (sync) current = watcher;
            start(watcher);
            try { await recovered(watcher); }
            catch (Exception ex) { onError(ex); }
            return true;
        }
        catch (Exception ex)
        {
            if (watcher is not null)
            {
                lock (sync) { if (ReferenceEquals(current, watcher)) current = null; }
                unsubscribe(watcher);
            }
            onError(ex);
            return false;
        }
    }
}
