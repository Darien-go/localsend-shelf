using System.Diagnostics;
using System.IO;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.System;

public sealed class FileWatcherService : IFileWatcherService
{
    private readonly object _gate = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _lifetime;
    private bool _disposed;

    public event EventHandler<FileArrivedEventArgs>? ImageArrived;
    public string? CurrentDirectory { get { lock (_gate) return _watcher?.Path; } }

    public void Start(string directoryPath)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var watcher = new FileSystemWatcher(Path.GetFullPath(directoryPath))
            {
                InternalBufferSize = 64 * 1024,
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size
            };
            watcher.Created += OnCandidate;
            watcher.Renamed += OnCandidate;
            Stop();
            _lifetime = new CancellationTokenSource();
            _watcher = watcher;
            try { watcher.EnableRaisingEvents = true; }
            catch
            {
                Stop();
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _watcher?.Dispose();
            _watcher = null;
            _pending.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Stop();
        }
    }

    private void OnCandidate(object sender, FileSystemEventArgs e)
    {
        if (e.Name is null or ['.' or '~', ..] || !AppConstants.IsSupportedImageFile(e.FullPath))
            return;

        lock (_gate)
        {
            if (sender != _watcher || !_pending.Add(e.FullPath))
                return;
            _ = NotifyWhenReadyAsync(e.FullPath, _lifetime!.Token);
        }
    }

    private async Task NotifyWhenReadyAsync(string path, CancellationToken ct)
    {
        try
        {
            await Task.Delay(40, ct).ConfigureAwait(false);
            var timer = Stopwatch.StartNew();
            long previous = 0;
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                ct.ThrowIfCancellationRequested();
                long size = ProbeSize(path);
                if (size < 0) return;
                if (size > 0 && size == previous)
                {
                    ct.ThrowIfCancellationRequested();
                    ImageArrived?.Invoke(this, new(path, size, DateTimeOffset.UtcNow));
                    // Keep this path reserved briefly after delivery for duplicate OS events.
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    return;
                }
                previous = size;
                await Task.Delay(60, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceError("图片到达事件处理失败：{0}", ex);
        }
        finally
        {
            lock (_gate)
            {
                // Stop may already have started a new session watching the same path.
                if (!ct.IsCancellationRequested) _pending.Remove(path);
            }
        }
    }

    private static long ProbeSize(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.Directory)) != 0)
                return -1;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return stream.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
