using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.UI;

public sealed class ShelfShellCoordinator : IShelfShellCoordinator
{
    private readonly IImagePipelineService _imagePipeline;
    private readonly ILocalSendDiscoveryService _localSendDiscovery;
    private readonly IFileWatcherService _fileWatcher;
    private readonly ITrayService _trayService;
    private readonly IWindowIntegrationService _windowIntegration;
    private readonly IDragDropService _dragDropService;
    private readonly IClipboardService _clipboardService;
    private readonly IFileSafetyService _fileSafetyService;
    private readonly ISettingsStore _settingsStore;
    private readonly Action _shutdownCallback;

    public ShelfShellCoordinator(
        IImagePipelineService imagePipeline,
        ILocalSendDiscoveryService localSendDiscovery,
        IFileWatcherService fileWatcher,
        ITrayService trayService,
        IWindowIntegrationService windowIntegration,
        IDragDropService dragDropService,
        IClipboardService clipboardService,
        IFileSafetyService fileSafetyService,
        ISettingsStore settingsStore,
        Action shutdownCallback)
    {
        _imagePipeline = imagePipeline;
        _localSendDiscovery = localSendDiscovery;
        _fileWatcher = fileWatcher;
        _trayService = trayService;
        _windowIntegration = windowIntegration;
        _dragDropService = dragDropService;
        _clipboardService = clipboardService;
        _fileSafetyService = fileSafetyService;
        _settingsStore = settingsStore;
        _shutdownCallback = shutdownCallback;
    }

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ShelfSession _session = new();
    private readonly Channel<FileArrivedEventArgs> _arrivals = Channel.CreateBounded<FileArrivedEventArgs>(256);
    private readonly Channel<PhotoViewModel> _jobs = Channel.CreateBounded<PhotoViewModel>(128);
    private readonly Channel<PhotoViewModel> _warmups = Channel.CreateBounded<PhotoViewModel>(128);
    private readonly Channel<Action> _updates = Channel.CreateBounded<Action>(64);
    private readonly int _parallelism = Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2));
    private readonly SemaphoreSlim _conversions = new(2);
    private readonly string _sessionFilePath = AppConstants.GetDefaultSessionFilePath();
    private readonly object _sessionWriteLock = new();
    private long _sessionVersion;
    private long _writtenSessionVersion;
    private CancellationTokenSource? _sweep;
    private volatile AppSettings _settings = new();
    private ShelfWindow? _shelf;
    private SettingsWindow? _dialog;
    private string? _directory;
    private volatile bool _disposed;

    public void Start()
    {
        _dispatcher.VerifyAccess();
        if (_disposed || _shelf != null) return;
        _settings = _settingsStore.Load();
        var path = string.IsNullOrWhiteSpace(_settings.WatchDirectory)
            ? DetectDirectory().DetectedPath : _settings.WatchDirectory;

        _trayService.PrimaryClick += Toggle;
        _trayService.OpenFolderRequested += OpenFolder;
        _trayService.OpenSettingsRequested += OpenSettings;
        _trayService.ExitRequested += Exit;
        _trayService.Initialize();
        _fileWatcher.ImageArrived += OnArrived;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { Watch(path); }
            catch (Exception ex) { Trace.TraceWarning("监听目录失败：{0}", ex); }
        }

        _shelf = new ShelfWindow(this, _windowIntegration, _session.Rows);
        new WindowInteropHelper(_shelf).EnsureHandle();
        var restored = RestorePersistedSession();
        Refresh();
        if (_directory == null)
            _trayService.ShowSubtleBalloonIfNeeded(AppConstants.AppName, "未能监听接收目录，请在设置中选择文件夹。");

        RunBackground(PumpArrivals);
        RunBackground(PumpUpdates);
        for (int i = 0; i < _parallelism; i++) RunBackground(Decode);
        // JPEG conversion can take much longer than thumbnail generation.
        // A separate queue lets the thumbnail workers move on to the next visible photo.
        for (int i = 0; i < 2; i++) RunBackground(WarmUp);
        RunBackground(Maintenance);
        if (restored.Count > 0)
            RunBackground(async token =>
            {
                foreach (var photo in restored)
                    await _jobs.Writer.WriteAsync(photo, token);
            });
    }

    private List<PhotoViewModel> RestorePersistedSession()
    {
        var saved = ShelfSession.LoadSnapshotFile(_sessionFilePath);
        if (saved.Count == 0) return [];
        var now = DateTimeOffset.UtcNow;
        var maxAge = TimeSpan.FromMinutes(Math.Max(1, _settings.AutoDismissAfterMinutes));
        var valid = saved.Where(e =>
            AppConstants.IsSupportedImageFile(e.OriginalPath) &&
            File.Exists(e.OriginalPath) &&
            (!_settings.EnableAutoDismissFromShelf || e.IsPinned || (now - e.ArrivedAt) < maxAge)).ToList();
        var restored = valid.Count > 0 ? _session.Restore(valid, _settings.BatchWindowSeconds) : [];
        if (valid.Count != saved.Count) PersistSessionSnapshot();
        return restored;
    }

    private void PersistSessionSnapshot()
    {
        var snapshot = _session.ExportSnapshot();
        long version = Interlocked.Increment(ref _sessionVersion);
        _ = Task.Run(() =>
        {
            lock (_sessionWriteLock)
            {
                if (version <= _writtenSessionVersion) return;
                ShelfSession.SaveSnapshotFile(_sessionFilePath, snapshot);
                _writtenSessionVersion = version;
            }
        });
    }

    private int DismissExpiredFromShelfUi()
    {
        if (!_settings.EnableAutoDismissFromShelf || _settings.AutoDismissAfterMinutes <= 0)
            return 0;
        var expired = _session.FindExpiredForDismiss(
            TimeSpan.FromMinutes(_settings.AutoDismissAfterMinutes),
            DateTimeOffset.UtcNow);
        if (expired.Count == 0) return 0;
        _session.Remove(expired);
        Refresh();
        PersistSessionSnapshot();
        return expired.Count;
    }

    private void Watch(string path)
    {
        _fileWatcher.Start(path);
        _directory = path;
    }

    private LocalSendDirectoryProbeResult DetectDirectory()
    {
        try { return _localSendDiscovery.DetectReceiveDirectory(); }
        catch (Exception ex)
        {
            Trace.TraceWarning("探测目录失败：{0}", ex);
            return new(null, "未能自动探测接收目录", false);
        }
    }

    private void Refresh()
    {
        string policy = _settings.EnableAutoDismissFromShelf
            ? $"{FormatMinutes(_settings.AutoDismissAfterMinutes)}后仅移出显示 · 原图保留"
            : "原图安全保留";
        _shelf?.Refresh(_session.Count, _directory, Math.Clamp(_settings.AutoHideSeconds, 3, 60), policy);
        _trayService.UpdateStatusTooltip(_directory == null ? "LocalSend Shelf · 未监听目录"
            : $"LocalSend Shelf · {_session.Count} 张照片");
    }

    private static string FormatMinutes(int minutes) => minutes switch
    {
        < 60 => $"{minutes}分钟",
        var m when m % 60 == 0 => $"{m / 60}小时",
        _ => $"{minutes}分钟"
    };

    private void Toggle(object? sender, EventArgs e) => Post(ToggleShelfVisibility);
    private void OpenSettings(object? sender, EventArgs e) => Post(OpenSettingsDialog);
    private void OpenFolder(object? sender, EventArgs e) => Post(OpenReceiveFolder);
    private void Exit(object? sender, EventArgs e) => Post(ShutdownApplication);
    private void Post(Action action) => _dispatcher.InvokeAsync(() => { if (!_disposed) action(); });

    public void ToggleShelfVisibility()
    {
        if (_shelf?.IsVisible == true) HideShelf();
        else ShowShelfNoActivate();
    }

    public void ShowShelfNoActivate() => _shelf?.Present();
    public void HideShelf() => _shelf?.Collapse();
    public void ShutdownApplication() => _shutdownCallback();

    internal void OpenReceiveFolder()
    {
        if (_directory == null) { OpenSettingsDialog(); return; }
        try { _fileSafetyService.OpenFolder(_directory); }
        catch (Exception)
        {
            if (_shelf?.IsVisible == true) _shelf.Notify("无法打开接收文件夹，请检查目录");
            else _trayService.ShowSubtleBalloonIfNeeded(AppConstants.AppName, "无法打开接收文件夹，请检查目录。");
        }
    }

    public void OpenSettingsDialog()
    {
        if (_dialog != null)
        {
            if (_dialog.WindowState == System.Windows.WindowState.Minimized)
                _dialog.WindowState = System.Windows.WindowState.Normal;
            _dialog.Activate();
            return;
        }
        _dialog = new SettingsWindow(_settings, _directory, DetectDirectory, Save, _windowIntegration);
        _dialog.Closed += (_, _) => _dialog = null;
        if (_shelf?.IsPinned == false) HideShelf();
        _dialog.Show();
    }

    private void Save(AppSettings next, string path)
    {
        var previous = _directory;
        bool changed = !string.Equals(previous, path, StringComparison.OrdinalIgnoreCase);
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位应用程序");
        bool startupApplied = false;
        try
        {
            if (changed)
            {
                _fileWatcher.Stop();
                _directory = null;
                Watch(path);
            }
            _fileSafetyService.SetLaunchAtStartup(next.LaunchAtStartup, executable);
            startupApplied = true;
            _settingsStore.Save(next);
        }
        catch
        {
            if (changed)
            {
                _fileWatcher.Stop();
                _directory = null;
                if (previous != null)
                    try { Watch(previous); }
                    catch (Exception ex) { Trace.TraceError("恢复监听失败：{0}", ex); }
            }
            if (startupApplied && _settings.LaunchAtStartup != next.LaunchAtStartup)
                _fileSafetyService.SetLaunchAtStartup(_settings.LaunchAtStartup, executable);
            Refresh();
            throw;
        }
        _sweep?.Cancel();
        _settings = next;
        DismissExpiredFromShelfUi();
        Refresh();
    }

    private void RunBackground(Func<CancellationToken, Task> work)
    {
        var token = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try { await work(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Trace.TraceError("后台任务异常：{0}", ex); }
        });
    }

    private async void OnArrived(object? sender, FileArrivedEventArgs file)
    {
        if (_disposed || !AppConstants.IsSupportedImageFile(file.FilePath)) return;
        try { await _arrivals.Writer.WriteAsync(file, _lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task PumpArrivals(CancellationToken token)
    {
        var reader = _arrivals.Reader;
        while (await reader.WaitToReadAsync(token))
        {
            await Task.Delay(50, token);
            var files = new List<FileArrivedEventArgs>();
            while (files.Count < 128 && reader.TryRead(out var file)) files.Add(file);
            var photos = await _dispatcher.InvokeAsync(() =>
            {
                _sweep?.Cancel(); // A new arrival may reuse a path from the sweep snapshot.
                var added = _session.Add(files, _settings.BatchWindowSeconds);
                if (added.Count != 0)
                {
                    PersistSessionSnapshot();
                    Refresh();
                    if (_settings.AutoPopupOnArrival &&
                        (!_settings.SuppressPopupInFullscreen || !_windowIntegration.IsFullscreenAppActive()))
                        ShowShelfNoActivate();
                }
                return added;
            }, DispatcherPriority.Background, token);

            foreach (var photo in photos) await _jobs.Writer.WriteAsync(photo, token);
        }
    }

    private async Task Decode(CancellationToken token)
    {
        await foreach (var photo in _jobs.Reader.ReadAllAsync(token))
        {
            try
            {
                var result = await _imagePipeline.GetOrCreateThumbnailAsync(photo.Item.OriginalPath, 320, token);
                var preview = new BitmapImage();
                using (var stream = File.OpenRead(result.ThumbnailPath))
                {
                    preview.BeginInit();
                    preview.CacheOption = BitmapCacheOption.OnLoad;
                    preview.StreamSource = stream;
                    preview.EndInit();
                }
                preview.Freeze();
                await _updates.Writer.WriteAsync(() => photo.SetPreview(result, preview), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Trace.TraceWarning("无法加载预览：{0}", ex.Message);
                await _updates.Writer.WriteAsync(() => photo.SetPreview(null, null), token);
            }
            if (photo.Item.IsHeic) await _warmups.Writer.WriteAsync(photo, token);
        }
    }

    private async Task WarmUp(CancellationToken token)
    {
        await foreach (var photo in _warmups.Reader.ReadAllAsync(token))
        {
            try { await Compatible(photo, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            { Trace.TraceWarning("预转换失败，使用时重试：{0}", ex.Message); }
        }
    }

    private async Task PumpUpdates(CancellationToken token)
    {
        var reader = _updates.Reader;
        while (await reader.WaitToReadAsync(token))
        {
            await Task.Delay(50, token);
            await _dispatcher.InvokeAsync(() =>
            {
                for (int i = 0; i < 64 && reader.TryRead(out var apply); i++) apply();
            }, DispatcherPriority.Background, token);
        }
    }

    // Also called from drag/copy. Cache validation and conversion always run off the UI thread.
    private Task<string> Compatible(PhotoViewModel photo, CancellationToken token) =>
        photo.CompatibleAsync(async path =>
        {
            await _conversions.WaitAsync(token);
            try { return await _imagePipeline.EnsureCompatibleFileAsync(path, _settings.HeicJpegQuality, token); }
            finally { _conversions.Release(); }
        });

    internal async Task<string[]> PrepareDrag(PhotoViewModel[] photos)
    {
        var token = _lifetime.Token;
        var paths = await Task.Run(() => Task.WhenAll(photos.Select(p => Compatible(p, token))), token);
        return photos.All(_session.Contains) ? paths : [];
    }

    internal void StartDrag(string[] paths) => _dragDropService.StartFileDrag(paths);

    internal async Task Copy(PhotoViewModel photo)
    {
        var token = _lifetime.Token;
        var data = await Task.Run(async () =>
        {
            string path = await Compatible(photo, token);
            string renderSource = File.Exists(photo.Item.OriginalPath) ? photo.Item.OriginalPath : path;
            var png = await _imagePipeline.RenderClipboardPngBytesAsync(renderSource, token);
            return (path, png);
        }, token);
        await _clipboardService.CopyImageForWebAndSocialAsync(data.path, data.png, token);
        _shelf?.Notify("已复制，可直接粘贴到微信 / AI / 网页");
    }

    internal void Reveal(PhotoViewModel photo) => _fileSafetyService.RevealInExplorer(photo.Item.OriginalPath);

    internal void TogglePin(PhotoViewModel photo)
    {
        _sweep?.Cancel();
        photo.TogglePin();
        PersistSessionSnapshot();
        _shelf?.Notify(photo.Item.IsPinned ? "已钉住，定时移出和清理都会跳过这张照片" : "已取消钉住");
    }

    internal async Task Remove(PhotoViewModel[] photos, bool recycle)
    {
        _sweep?.Cancel();
        var token = _lifetime.Token;
        var removed = new List<PhotoViewModel>();
        int recycledCount = 0;
        int alreadyGoneCount = 0;
        foreach (var photo in photos)
        {
            if (!_session.Contains(photo)) continue;
            if (!recycle) { removed.Add(photo); continue; }
            if (!File.Exists(photo.Item.OriginalPath))
            {
                removed.Add(photo);
                alreadyGoneCount++;
                continue;
            }
            try
            {
                if (await _fileSafetyService.MoveToRecycleBinAsync(photo.Item.OriginalPath, token))
                {
                    removed.Add(photo);
                    recycledCount++;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            { Trace.TraceWarning("回收失败：{0}", ex.Message); }
        }
        _session.Remove(removed);
        PersistSessionSnapshot();
        Refresh();
        string message;
        if (!recycle)
            message = "已移出架子，原图保留在接收文件夹";
        else if (removed.Count == photos.Length && alreadyGoneCount == 0)
            message = "已移入 Windows 回收站";
        else if (removed.Count == photos.Length && recycledCount == 0)
            message = "原图已不在原位置（可能被其他工具移走），已从架子移出";
        else if (removed.Count == photos.Length)
            message = $"已将 {recycledCount} 张移入回收站，其余原图已不在原位置";
        else
            message = "部分原图正被占用或无法移入回收站，已保留";
        _shelf?.Notify(message);
    }

    private async Task Maintenance(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), token);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        int tickCount = 0;
        do
        {
            // View-only auto-dismiss runs every minute so short intervals (e.g. 30 min) are accurate.
            await _dispatcher.InvokeAsync(DismissExpiredFromShelfUi, DispatcherPriority.Background, token);

            bool runHeavyMaintenance = tickCount % 30 == 0;
            tickCount++;
            if (!runHeavyMaintenance) continue;

            var settings = _settings;
            try
            {
                await _imagePipeline.PurgeExpiredCacheAsync(settings.MaxCacheSizeBytes,
                    TimeSpan.FromHours(settings.CacheTtlHours), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            { Trace.TraceWarning("缓存清理失败：{0}", ex.Message); }

            using var sweep = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                var snapshot = await _dispatcher.InvokeAsync(() =>
                {
                    _sweep = sweep;
                    settings = _settings;
                    return _session.Tracked.Where(p => !p.Item.IsPinned).ToArray();
                }, DispatcherPriority.Background, token);
                if (!settings.EnableAutoRecycleOriginals || !settings.AutoRecycleConfirmedByUser) continue;
                var items = snapshot.Select(p => p.Item).ToArray();
                if (await _fileSafetyService.RunAutoRecycleSweepAsync(items, settings, sweep.Token) > 0)
                {
                    var missing = snapshot.Where(p => !File.Exists(p.Item.OriginalPath)).ToArray();
                    await _dispatcher.InvokeAsync(() =>
                    {
                        _session.Remove(missing);
                        PersistSessionSnapshot();
                        Refresh();
                    }, DispatcherPriority.Background, token);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            { Trace.TraceWarning("原图清理中止：{0}", ex.Message); }
            finally
            {
                if (!token.IsCancellationRequested) await _dispatcher.InvokeAsync(() => _sweep = null);
            }
        } while (await timer.WaitForNextTickAsync(token));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _fileWatcher.ImageArrived -= OnArrived;
        _trayService.PrimaryClick -= Toggle;
        _trayService.OpenFolderRequested -= OpenFolder;
        _trayService.OpenSettingsRequested -= OpenSettings;
        _trayService.ExitRequested -= Exit;
        _fileWatcher.Dispose();
        _trayService.Dispose();
        _dialog?.Close();
        _shelf?.Close();
        _shelf = null;
    }
}
