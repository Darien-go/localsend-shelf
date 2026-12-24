namespace LocalSendShelf.Image;

// A caller can stop waiting without cancelling work still needed by another caller.
// CancellationTokenSource disposal and Pending removal happen only after the background
// work has completely exited, preventing ObjectDisposedException and concurrent-write races.
internal sealed class SharedRequest<T>
{
    private static readonly Dictionary<string, SharedRequest<T>> Pending =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task<T> _work;
    private int _waiters;
    private int _activeCancelCalls;
    private bool _cancelling;
    private bool _workDone;
    private bool _disposed;

    private SharedRequest(string key, Func<CancellationToken, Task<T>> start)
    {
        // Do not pass _cancellation.Token to Task.Run itself so RunWorkAsync's finally block
        // is guaranteed to execute even if cancelled before thread-pool dispatch.
        _work = Task.Run(() => RunWorkAsync(key, start));
    }

    private async Task<T> RunWorkAsync(string key, Func<CancellationToken, Task<T>> start)
    {
        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            return await start(_cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            bool disposeNow = false;
            lock (Pending)
            {
                _workDone = true;
                if (Pending.TryGetValue(key, out var current) && ReferenceEquals(current, this))
                    Pending.Remove(key);

                if (_activeCancelCalls == 0 && !_disposed)
                {
                    _disposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
                _cancellation.Dispose();
        }
    }

    public static async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> start, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SharedRequest<T>? retiring = null;
            SharedRequest<T>? request = null;

            lock (Pending)
            {
                if (Pending.TryGetValue(key, out var existing))
                {
                    if (existing._cancelling || existing._workDone)
                    {
                        // Wait for the retiring request to finish completely before starting fresh
                        // so two executions for the same key never write the same cache path concurrently.
                        retiring = existing;
                    }
                    else
                    {
                        request = existing;
                        request._waiters++;
                    }
                }
                else
                {
                    request = new SharedRequest<T>(key, start) { _waiters = 1 };
                    Pending.Add(key, request);
                }
            }

            if (retiring is not null)
            {
                await WaitForCompletionQuietlyAsync(retiring._work, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                return await request!._work.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                bool shouldCancel = false;
                lock (Pending)
                {
                    request!._waiters--;
                    if (request._waiters == 0 && !request._workDone && !request._cancelling)
                    {
                        request._cancelling = true;
                        request._activeCancelCalls++;
                        shouldCancel = true;
                    }
                }

                if (shouldCancel)
                {
                    try
                    {
                        request!._cancellation.Cancel();
                    }
                    finally
                    {
                        bool disposeNow = false;
                        lock (Pending)
                        {
                            request!._activeCancelCalls--;
                            if (request._workDone && request._activeCancelCalls == 0 && !request._disposed)
                            {
                                request._disposed = true;
                                disposeNow = true;
                            }
                        }

                        if (disposeNow)
                            request!._cancellation.Dispose();
                    }
                }
            }
        }
    }

    private static async Task WaitForCompletionQuietlyAsync(Task work, CancellationToken ct)
    {
        try
        {
            await work.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore cancellation/errors from the retiring request; the next loop iteration starts fresh.
        }
    }
}
