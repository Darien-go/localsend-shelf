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
    private readonly Dictionary<string, (long Size, long WriteTicks)> _delivered = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _lifetime;
    private long _generation;
    private volatile bool _includeNonImageFiles;
    private bool _disposed;

    public event EventHandler<FileArrivedEventArgs>? ImageArrived;
    public string? CurrentDirectory { get { lock (_gate) return _watcher?.Path; } }

    public void SetIncludeNonImageFiles(bool include)
        => _includeNonImageFiles = include;

    public void Start(string directoryPath)
    {
        string normalized = Path.GetFullPath(directoryPath);
        if (IsInsideCacheDirectory(normalized))
            throw new InvalidOperationException("不能监听软件自身的内部缓存目录。");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopCore();
            _generation++;
            long gen = _generation;
            _lifetime = new CancellationTokenSource();
            StartWatcherCore(normalized, gen);
        }
    }

    private void StartWatcherCore(string normalizedPath, long gen)
    {
        var watcher = new FileSystemWatcher(normalizedPath)
        {
            InternalBufferSize = 64 * 1024,
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size | NotifyFilters.LastWrite
        };
        watcher.Created += OnCandidate;
        watcher.Renamed += OnRenamed;
        watcher.Changed += OnCandidate;
        watcher.Deleted += OnDeleted;
        watcher.Error += (_, e) => OnWatcherError(normalizedPath, gen, e.GetException());
        _watcher = watcher;
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            StopCore();
            throw;
        }
    }

    private void OnWatcherError(string normalizedPath, long gen, Exception? ex)
    {
        Trace.TraceWarning("目录监听遇到异常，正在尝试自动重连：{0}", ex?.Message);
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || _generation != gen || !Directory.Exists(normalizedPath))
                    return;
                try
                {
                    _watcher?.Dispose();
                    _watcher = null;
                    StartWatcherCore(normalizedPath, gen);
                }
                catch (Exception restartEx)
                {
                    Trace.TraceError("目录监听重连失败：{0}", restartEx.Message);
                }
            }
        });
    }

    public void Stop()
    {
        lock (_gate)
            StopCore();
    }

    private void StopCore()
    {
        _generation++;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _watcher?.Dispose();
        _watcher = null;
        _pending.Clear();
        _delivered.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopCore();
        }
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        lock (_gate)
        {
            if (sender != _watcher)
                return;
            _delivered.Remove(e.FullPath);
        }
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        lock (_gate)
        {
            if (sender == _watcher)
                _delivered.Remove(e.OldFullPath);
        }

        OnCandidate(sender, e);
    }

    private void OnCandidate(object sender, FileSystemEventArgs e)
    {
        if (e.Name is null or ['.' or '~', ..] || !AppConstants.IsSupportedShelfFile(e.FullPath, _includeNonImageFiles))
            return;

        if (IsInsideCacheDirectory(e.FullPath))
            return;

        lock (_gate)
        {
            if (sender != _watcher || _lifetime == null || !_pending.Add(e.FullPath))
                return;
            long gen = _generation;
            _ = NotifyWhenReadyAsync(e.FullPath, gen, _lifetime.Token);
        }
    }

    private async Task NotifyWhenReadyAsync(string path, long gen, CancellationToken ct)
    {
        try
        {
            await Task.Delay(40, ct).ConfigureAwait(false);
            var timer = Stopwatch.StartNew();
            long previousSize = 0;
            long previousTicks = 0;
            while (timer.Elapsed < TimeSpan.FromSeconds(30))
            {
                ct.ThrowIfCancellationRequested();
                var (size, writeTicks) = ProbeFile(path);
                if (size < 0) return;
                if (size > 0 && size == previousSize && writeTicks == previousTicks)
                {
                    bool shouldDeliver;
                    lock (_gate)
                    {
                        if (ct.IsCancellationRequested || gen != _generation)
                            return;
                        if (_delivered.TryGetValue(path, out var prev) && prev.Size == size && prev.WriteTicks == writeTicks)
                            shouldDeliver = false;
                        else
                        {
                            _delivered[path] = (size, writeTicks);
                            shouldDeliver = true;
                        }
                    }

                    if (shouldDeliver)
                        ImageArrived?.Invoke(this, new(path, size, DateTimeOffset.UtcNow));
                    return;
                }
                previousSize = size;
                previousTicks = writeTicks;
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
                if (gen == _generation)
                    _pending.Remove(path);
            }
        }
    }

    private static (long Size, long WriteTicks) ProbeFile(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            if ((attr & (FileAttributes.Hidden | FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return (-1, 0);
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return (stream.Length, File.GetLastWriteTimeUtc(path).Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    private static bool IsInsideCacheDirectory(string path)
    {
        string cacheRoot = Path.GetFullPath(AppConstants.GetDefaultCacheDirectory())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return candidate.Equals(cacheRoot, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(cacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
