namespace LocalSendShelf.Image;

// A caller can stop waiting without cancelling work still needed by another caller.
internal sealed class SharedRequest<T>
{
    private static readonly Dictionary<string, SharedRequest<T>> Pending =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task<T> _work;
    private int _waiters;

    private SharedRequest(Func<CancellationToken, Task<T>> start)
    {
        var token = _cancellation.Token;
        _work = Task.Run(() => start(token), token);
    }

    public static async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SharedRequest<T> request;
        lock (Pending)
        {
            if (!Pending.TryGetValue(key, out request!))
                Pending.Add(key, request = new SharedRequest<T>(start));
            request._waiters++;
        }

        try
        {
            return await request._work.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (Pending)
            {
                if (--request._waiters == 0)
                {
                    Pending.Remove(key);
                    if (!request._work.IsCompleted)
                        request._cancellation.Cancel();
                    request._cancellation.Dispose();
                }
            }
        }
    }
}
