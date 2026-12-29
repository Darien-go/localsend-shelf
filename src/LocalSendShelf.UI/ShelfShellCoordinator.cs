using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Localization;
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
    private readonly string _sessionFilePath;
    private readonly string _cacheDirectory;
    private readonly bool _createWindow;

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
        : this(
            imagePipeline,
            localSendDiscovery,
            fileWatcher,
            trayService,
            windowIntegration,
            dragDropService,
            clipboardService,
            fileSafetyService,
            settingsStore,
            shutdownCallback,
            sessionFilePath: null,
            cacheDirectory: null,
            createWindow: true)
    {
    }

    internal ShelfShellCoordinator(
        IImagePipelineService imagePipeline,
        ILocalSendDiscoveryService localSendDiscovery,
        IFileWatcherService fileWatcher,
        ITrayService trayService,
        IWindowIntegrationService windowIntegration,
        IDragDropService dragDropService,
        IClipboardService clipboardService,
        IFileSafetyService fileSafetyService,
        ISettingsStore settingsStore,
        Action shutdownCallback,
        string? sessionFilePath,
        string? cacheDirectory,
        bool createWindow)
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
        _sessionFilePath = string.IsNullOrWhiteSpace(sessionFilePath)
            ? AppConstants.GetDefaultSessionFilePath()
            : sessionFilePath;
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? AppConstants.GetDefaultCacheDirectory()
            : cacheDirectory;
        _createWindow = createWindow;
    }

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ShelfSession _session = new();
    private readonly Channel<FileArrivedEventArgs> _arrivals = Channel.CreateBounded<FileArrivedEventArgs>(256);
    private readonly Channel<PhotoViewModel> _jobs = Channel.CreateBounded<PhotoViewModel>(128);
    private readonly Channel<PhotoViewModel> _warmups = Channel.CreateBounded<PhotoViewModel>(
        new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly Channel<Action> _updates = Channel.CreateBounded<Action>(64);
    private readonly int _parallelism = Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2));
    private readonly SemaphoreSlim _conversions = new(2);
    private readonly Dictionary<string, ShelfItem> _hiddenRecycleItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sessionWriteLock = new();
    private const long TrayToggleDebounceMs = 180;
    private long _sessionVersion;
    private long _lastAutoCollapseTick;
    private bool _started;
    private bool _sessionLoadedForActiveDirectory;
    private CancellationTokenSource? _sweep;
    private volatile AppSettings _settings = new();
    private ShelfWindow? _shelf;
    private SettingsWindow? _dialog;
    private Window? _trayMenuHost;
    private ContextMenu? _trayContextMenu;
    private string? _directory;
    private volatile bool _disposed;

    internal TimeSpan JustCopiedFeedbackDuration { get; set; } = TimeSpan.FromMilliseconds(1200);
    internal ShelfSession Session => _session;
    internal IReadOnlyDictionary<string, ShelfItem> HiddenRecycleItems => _hiddenRecycleItems;
    internal string? LastNotificationMessage { get; private set; }
    internal void SaveSettings(AppSettings next, string path) => Save(next, path);

    private void NotifyShelf(string message)
    {
        LastNotificationMessage = message;
        _shelf?.Notify(message);
    }

    internal void SetCategoryFilter(ShelfFileCategory category)
    {
        _session.SetFilter(category);
        Refresh();
    }

    internal Task<bool> OpenItemWithDefaultAppAsync(PhotoViewModel photo) =>
        OpenPathWithDefaultAppAsync(photo.Item.OriginalPath);

    internal void OpenItemWithDefaultApp(PhotoViewModel photo) =>
        _ = OpenPathWithDefaultAppAsync(photo.Item.OriginalPath);

    internal void OpenPathWithDefaultApp(string? path) =>
        _ = OpenPathWithDefaultAppAsync(path);

    internal Task<bool> OpenPathWithDefaultAppAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            !InActiveDirectory(path) ||
            !AppConstants.IsSafeToOpenWithDefaultApp(path))
        {
            NotifyShelf(UiStrings.T(
                "出于安全考虑，不支持直接运行此类文件",
                "Blocked for safety: this file type cannot be opened directly"));
            return Task.FromResult(false);
        }

        if (!File.Exists(path))
        {
            NotifyShelf(UiStrings.T(
                "无法打开该文件，可能已被移走",
                "Unable to open file (it may have been moved)"));
            return Task.FromResult(false);
        }

        var token = _lifetime.Token;
        return Task.Run(async () =>
        {
            bool opened = false;
            try
            {
                opened = _fileSafetyService.OpenWithDefaultApp(path);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("默认应用打开文件失败：{0}", ex.Message);
                opened = false;
            }

            if (!opened && !_disposed && !token.IsCancellationRequested)
            {
                try
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (!_disposed)
                        {
                            NotifyShelf(UiStrings.T(
                                "无法打开该文件，可能已被移走",
                                "Unable to open file (it may have been moved)"));
                        }
                    }, DispatcherPriority.Background, token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
            }

            return opened;
        });
    }

    internal async Task CopyLiveVideo(PhotoViewModel photo)
    {
        if (!photo.Item.IsLivePhoto || string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath))
            return;

        string videoPath = photo.Item.LivePhotoVideoPath;
        if (!File.Exists(videoPath))
        {
            NotifyShelf(UiStrings.T("实况视频文件已不在原位置", "Live Video file is no longer available"));
            return;
        }

        var token = _lifetime.Token;
        await _clipboardService.CopyFilesAsync([videoPath], token);
        TriggerJustCopiedFeedback(photo);
        NotifyShelf(UiStrings.T("已复制实况视频 (.MOV)", "Copied Live Video (.MOV)"));
    }

    internal void SplitLivePhoto(PhotoViewModel photo)
    {
        var movCard = _session.SplitLivePhoto(photo);
        if (movCard == null) return;

        _hiddenRecycleItems.Remove(movCard.Item.OriginalPath);
        PersistSessionSnapshot();
        Refresh();
        RunBackground(async token => await _jobs.Writer.WriteAsync(movCard, token));
        NotifyShelf(UiStrings.T("已展开实况视频为独立卡片", "Split Live Photo into separate cards"));
    }

    public void Start()
    {
        _dispatcher.VerifyAccess();
        if (_disposed || _started) return;
        _started = true;

        _settings = _settingsStore.Load();
        UiStrings.SetLanguage(_settings.UiLanguage);

        var path = string.IsNullOrWhiteSpace(_settings.WatchDirectory)
            ? DetectDirectory().DetectedPath : _settings.WatchDirectory;

        _trayService.PrimaryClick += Toggle;
        _trayService.OpenFolderRequested += OpenFolder;
        _trayService.OpenSettingsRequested += OpenSettings;
        _trayService.ExitRequested += Exit;
        _trayService.ContextMenuRequested += OnTrayContextMenuRequested;
        _trayService.Initialize();
        _fileWatcher.ImageArrived += OnArrived;
        _fileWatcher.SetIncludeNonImageFiles(_settings.IncludeNonImageFiles);
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { Watch(path); }
            catch (Exception ex) { Trace.TraceWarning("监听目录失败：{0}", ex); }
        }

        if (_createWindow)
        {
            _shelf = new ShelfWindow(this, _windowIntegration, _session.Rows);
            new WindowInteropHelper(_shelf).EnsureHandle();
        }
        RestorePersistedSession();
        Refresh();
        if (_directory == null)
        {
            _trayService.ShowSubtleBalloonIfNeeded(
                AppConstants.AppName,
                UiStrings.T("未能监听接收目录，请在设置中选择文件夹。", "Unable to watch receive folder. Please choose one in Settings."));
        }

        RunBackground(PumpArrivals);
        RunBackground(PumpUpdates);
        for (int i = 0; i < _parallelism; i++) RunBackground(Decode);
        // JPEG conversion can take much longer than thumbnail generation.
        // A separate queue lets the thumbnail workers move on to the next visible photo.
        for (int i = 0; i < 2; i++) RunBackground(WarmUp);
        RunBackground(Maintenance);
    }

    private void RestorePersistedSession()
    {
        _sessionLoadedForActiveDirectory = false;
        TryRecoverSessionForActiveDirectory(out _, clearHiddenBeforeLoad: true);
    }

    private bool TryRecoverSessionForActiveDirectory(out bool ioLocked, bool clearHiddenBeforeLoad = false)
    {
        ioLocked = false;
        if (string.IsNullOrWhiteSpace(_directory)) return false;
        if (_sessionLoadedForActiveDirectory) return true;

        var load = ShelfSession.LoadSnapshotFile(_sessionFilePath);
        switch (load.Status)
        {
            case SnapshotLoadStatus.Missing:
                if (clearHiddenBeforeLoad) _hiddenRecycleItems.Clear();
                _sessionLoadedForActiveDirectory = true;
                return true;

            case SnapshotLoadStatus.Corrupt:
                ShelfSession.BackupCorruptSnapshotFile(_sessionFilePath);
                if (clearHiddenBeforeLoad) _hiddenRecycleItems.Clear();
                _sessionLoadedForActiveDirectory = true;
                FlushSessionSnapshotSynchronously();
                _trayService.ShowSubtleBalloonIfNeeded(
                    AppConstants.AppName,
                    UiStrings.T(
                        "历史面板记录已损坏并自动重置，电脑中的原文件完全不受影响。",
                        "Shelf history was corrupted and reset. Your original files are untouched."));
                return true;

            case SnapshotLoadStatus.IoError:
                ioLocked = true;
                return false;

            case SnapshotLoadStatus.Loaded:
                ApplyLoadedSnapshot(load.Entries, clearHiddenBeforeLoad);
                return true;

            default:
                return false;
        }
    }

    private void ApplyLoadedSnapshot(IReadOnlyList<PersistedShelfEntry> saved, bool clearHiddenBeforeLoad)
    {
        var now = DateTimeOffset.UtcNow;
        var maxAge = TimeSpan.FromMinutes(Math.Max(1, _settings.AutoDismissAfterMinutes));
        bool recycleActive = IsAutoRecycleActive(_settings);

        var visibleEntries = new List<PersistedShelfEntry>();
        bool snapshotSanitized = false;
        if (clearHiddenBeforeLoad) _hiddenRecycleItems.Clear();

        foreach (var rawEntry in saved)
        {
            if (rawEntry is null
                || !AppConstants.IsSupportedShelfFile(rawEntry.OriginalPath, _settings.IncludeNonImageFiles)
                || !File.Exists(rawEntry.OriginalPath))
                continue;
            if (!InActiveDirectory(rawEntry.OriginalPath)) continue;

            var entry = rawEntry;
            if (!string.IsNullOrWhiteSpace(entry.LivePhotoVideoPath) &&
                (!InActiveDirectory(entry.LivePhotoVideoPath) ||
                 !AppConstants.IsLivePhotoCompanionExtension(Path.GetExtension(entry.LivePhotoVideoPath)) ||
                 !File.Exists(entry.LivePhotoVideoPath)))
            {
                entry = entry with
                {
                    LivePhotoVideoPath = null,
                    LivePhotoVideoSizeBytes = 0,
                    LivePhotoVideoLastWriteUtcTicks = 0,
                    LivePhotoVideoIdentityKey = null
                };
                snapshotSanitized = true;
            }

            // When Live Photo grouping is disabled, unfold persisted folded entries into independent still + .MOV entries.
            PersistedShelfEntry? splitMovEntry = null;
            if (!_settings.GroupLivePhotos && !string.IsNullOrWhiteSpace(entry.LivePhotoVideoPath))
            {
                string movPath = entry.LivePhotoVideoPath;
                long movSize = entry.LivePhotoVideoSizeBytes;
                if (movSize <= 0)
                {
                    try { movSize = new FileInfo(movPath).Length; }
                    catch { }
                }

                if (AppConstants.IsSupportedShelfFile(movPath, _settings.IncludeNonImageFiles))
                {
                    splitMovEntry = new PersistedShelfEntry(
                        movPath,
                        movSize,
                        entry.ArrivedAt,
                        entry.IsPinned,
                        entry.DismissedFromShelf,
                        entry.LivePhotoVideoLastWriteUtcTicks,
                        entry.LivePhotoVideoIdentityKey,
                        LivePhotoSplit: entry.LivePhotoSplit);
                }

                entry = entry with
                {
                    LivePhotoVideoPath = null,
                    LivePhotoVideoSizeBytes = 0,
                    LivePhotoVideoLastWriteUtcTicks = 0,
                    LivePhotoVideoIdentityKey = null
                };
                snapshotSanitized = true;
            }

            bool expiredForView = _settings.EnableAutoDismissFromShelf && !entry.IsPinned && (now - entry.ArrivedAt) >= maxAge;
            if (entry.IsPinned || (!entry.DismissedFromShelf && !expiredForView))
            {
                visibleEntries.Add(entry);
                if (splitMovEntry != null)
                    visibleEntries.Add(splitMovEntry);
            }
            else if (recycleActive)
            {
                if (HasFileIdentity(entry.FileIdentityKey, entry.FileLastWriteUtcTicks))
                    _hiddenRecycleItems[entry.OriginalPath] = entry.ToItem("hidden");

                if (splitMovEntry != null &&
                    HasFileIdentity(splitMovEntry.FileIdentityKey, splitMovEntry.FileLastWriteUtcTicks))
                {
                    _hiddenRecycleItems[splitMovEntry.OriginalPath] = splitMovEntry.ToItem("hidden");
                }
                else if (!string.IsNullOrWhiteSpace(entry.LivePhotoVideoPath)
                    && InActiveDirectory(entry.LivePhotoVideoPath)
                    && HasFileIdentity(entry.LivePhotoVideoIdentityKey, entry.LivePhotoVideoLastWriteUtcTicks))
                {
                    var companion = CreateLivePhotoCompanionItem(entry.ToItem("hidden"), "hidden");
                    if (companion != null)
                        _hiddenRecycleItems[companion.OriginalPath] = companion;
                }
            }
        }

        var restored = _session.Add(visibleEntries, _settings.BatchWindowSeconds, _settings.GroupLivePhotos);
        foreach (var tracked in _session.Tracked)
        {
            _hiddenRecycleItems.Remove(tracked.Item.OriginalPath);
            if (tracked.Item.IsLivePhoto && !string.IsNullOrWhiteSpace(tracked.Item.LivePhotoVideoPath))
                _hiddenRecycleItems.Remove(tracked.Item.LivePhotoVideoPath);
        }
        _sessionLoadedForActiveDirectory = true;

        if (clearHiddenBeforeLoad && (snapshotSanitized || restored.Count + _hiddenRecycleItems.Count != saved.Count))
            PersistSessionSnapshot();
        else if (!clearHiddenBeforeLoad && restored.Count > 0)
            Refresh();

        if (restored.Count > 0)
            RunBackground(async token =>
            {
                foreach (var photo in restored)
                    await _jobs.Writer.WriteAsync(photo, token);
            });
    }

    private static bool HasFileIdentity(string? key, long ticks) =>
        !string.IsNullOrWhiteSpace(key) && ticks > 0;

    private static ShelfItem? CreateLivePhotoCompanionItem(ShelfItem item, string batchId)
    {
        if (!item.IsLivePhoto || string.IsNullOrWhiteSpace(item.LivePhotoVideoPath))
            return null;

        return new ShelfItem
        {
            Id = Guid.NewGuid().ToString("N"),
            BatchId = batchId,
            OriginalPath = item.LivePhotoVideoPath,
            FileName = Path.GetFileName(item.LivePhotoVideoPath),
            Extension = Path.GetExtension(item.LivePhotoVideoPath).ToLowerInvariant(),
            FileSizeBytes = item.LivePhotoVideoSizeBytes,
            ArrivedAt = item.ArrivedAt,
            IsPinned = item.IsPinned,
            FileLastWriteUtcTicks = item.LivePhotoVideoLastWriteUtcTicks,
            FileIdentityKey = item.LivePhotoVideoIdentityKey
        };
    }

    private PersistedShelfEntry CaptureArrival(FileArrivedEventArgs file)
    {
        long ticks = 0;
        string? identity = null;
        try
        {
            ticks = File.GetLastWriteTimeUtc(file.FilePath).Ticks;
            identity = _fileSafetyService.CaptureFileIdentity(file.FilePath);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("采集原图身份失败：{0}", ex);
        }
        return new(file.FilePath, file.FileSizeBytes, file.ArrivedAt, IsPinned: false,
            FileLastWriteUtcTicks: ticks, FileIdentityKey: identity);
    }

    private static string NormalizeDir(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private bool InActiveDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || _directory == null) return false;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            string fullPath = Path.GetFullPath(path);
            return Path.GetDirectoryName(fullPath) is { } parent &&
                string.Equals(NormalizeDir(parent), NormalizeDir(_directory), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private bool IsAutoRecycleActive(AppSettings settings)
        => settings.EnableAutoRecycleOriginals
        && settings.AutoRecycleConfirmedByUser
        && !string.IsNullOrWhiteSpace(settings.AutoRecycleAuthorizedDirectory)
        && !string.IsNullOrWhiteSpace(_directory)
        && string.Equals(NormalizeDir(settings.AutoRecycleAuthorizedDirectory), NormalizeDir(_directory), StringComparison.OrdinalIgnoreCase);

    private void PersistSessionSnapshot()
    {
        if (_directory == null || !_sessionLoadedForActiveDirectory) return;
        var snapshot = _session.ExportSnapshot(_hiddenRecycleItems.Values);
        long version = Interlocked.Increment(ref _sessionVersion);
        _ = Task.Run(() =>
        {
            lock (_sessionWriteLock)
            {
                if (version != Interlocked.Read(ref _sessionVersion)) return;
                ShelfSession.SaveSnapshotFile(_sessionFilePath, snapshot);
            }
        });
    }

    private bool FlushSessionSnapshotSynchronously(IReadOnlySet<string>? excludedPaths = null)
    {
        if (_directory == null || !_sessionLoadedForActiveDirectory) return false;
        // Invalidate queued writes even if the synchronous replacement fails.
        Interlocked.Increment(ref _sessionVersion);
        try
        {
            var snapshot = _session.ExportSnapshot(_hiddenRecycleItems.Values, excludedPaths);
            lock (_sessionWriteLock)
            {
                return ShelfSession.SaveSnapshotFile(_sessionFilePath, snapshot);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("同步保存架子记录失败：{0}", ex);
            return false;
        }
    }

    internal int DismissExpiredFromShelfUi()
    {
        if (!_sessionLoadedForActiveDirectory)
            TryRecoverSessionForActiveDirectory(out _);
        if (!_settings.EnableAutoDismissFromShelf || _settings.AutoDismissAfterMinutes <= 0)
            return 0;
        var expired = _session.FindExpiredForDismiss(
            TimeSpan.FromMinutes(_settings.AutoDismissAfterMinutes),
            DateTimeOffset.UtcNow);
        if (expired.Count == 0) return 0;

        bool keepForRecycle = IsAutoRecycleActive(_settings);
        if (keepForRecycle)
        {
            foreach (var photo in expired)
            {
                if (photo.Item.IsPinned) continue;

                if (InActiveDirectory(photo.Item.OriginalPath) &&
                    HasFileIdentity(photo.Item.FileIdentityKey, photo.Item.FileLastWriteUtcTicks))
                    _hiddenRecycleItems[photo.Item.OriginalPath] = photo.Item;

                if (photo.Item.IsLivePhoto &&
                    !string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath) &&
                    InActiveDirectory(photo.Item.LivePhotoVideoPath) &&
                    HasFileIdentity(photo.Item.LivePhotoVideoIdentityKey, photo.Item.LivePhotoVideoLastWriteUtcTicks))
                {
                    var companion = CreateLivePhotoCompanionItem(photo.Item, "hidden");
                    if (companion != null)
                        _hiddenRecycleItems[companion.OriginalPath] = companion;
                }
            }
        }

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
            return new(null, UiStrings.T("未能自动探测接收目录", "Unable to auto-detect receive folder"), false);
        }
    }

    private void Refresh()
    {
        bool recycleActive = IsAutoRecycleActive(_settings);
        string policyShort = recycleActive
            ? UiStrings.T("🛡 定时回收", "🛡 Auto-recycle")
            : UiStrings.T("🛡 原文件保留", "🛡 Files kept");
        string policyTooltip = (_settings.EnableAutoDismissFromShelf, recycleActive) switch
        {
            (true, true) => UiStrings.T(
                $"{FormatMinutes(_settings.AutoDismissAfterMinutes)} 后从面板移出 · {_settings.AutoRecycleAfterHours} 小时后原文件移入回收站",
                $"Hide after {FormatMinutes(_settings.AutoDismissAfterMinutes)} · Recycle originals after {_settings.AutoRecycleAfterHours}h"),
            (true, false) => UiStrings.T(
                $"{FormatMinutes(_settings.AutoDismissAfterMinutes)} 后仅从面板移出 · 电脑原文件安全保留",
                $"Hide after {FormatMinutes(_settings.AutoDismissAfterMinutes)} · Original files kept safely"),
            (false, true) => UiStrings.T(
                $"原文件将在 {_settings.AutoRecycleAfterHours} 小时后移入 Windows 回收站",
                $"Original files auto-recycle after {_settings.AutoRecycleAfterHours}h"),
            (false, false) => UiStrings.T("原文件安全保留在接收文件夹", "Original files kept safely in receive folder")
        };
        _shelf?.Refresh(_session.Count, _directory, Math.Clamp(_settings.AutoHideSeconds, 3, 60), policyShort, policyTooltip);

        bool allImages = _session.Count == 0 || _session.Tracked.All(p => p.Item.IsImage);
        string countText = allImages
            ? UiStrings.T($"{_session.Count} 张照片", $"{_session.Count} {(_session.Count == 1 ? "photo" : "photos")}")
            : UiStrings.T($"{_session.Count} 项文件", $"{_session.Count} {(_session.Count == 1 ? "item" : "items")}");
        _trayService.UpdateStatusTooltip(_directory == null
            ? UiStrings.T("LocalSend Shelf · 未监听目录", "LocalSend Shelf · No folder")
            : $"LocalSend Shelf · {countText}");
    }

    private static string FormatMinutes(int minutes) => minutes switch
    {
        < 60 => UiStrings.T($"{minutes} 分钟", $"{minutes}m"),
        var m when m % 60 == 0 => UiStrings.T($"{m / 60} 小时", $"{m / 60}h"),
        _ => UiStrings.T($"{minutes} 分钟", $"{minutes}m")
    };

    private void Toggle(object? sender, EventArgs e) => Post(ToggleShelfVisibility);
    private void OpenSettings(object? sender, EventArgs e) => Post(OpenSettingsDialog);
    private void OpenFolder(object? sender, EventArgs e) => Post(OpenReceiveFolder);
    private void Exit(object? sender, EventArgs e) => Post(ShutdownApplication);
    private void OnTrayContextMenuRequested(object? sender, (int ScreenX, int ScreenY) coords) =>
        Post(() => ShowTrayContextMenu(coords.ScreenX, coords.ScreenY));
    private void Post(Action action) => _dispatcher.InvokeAsync(() => { if (!_disposed) action(); });

    internal void RecordAutoCollapseByOutsideClick() =>
        _lastAutoCollapseTick = Environment.TickCount64;

    public void ToggleShelfVisibility()
    {
        if (_shelf?.IsEffectivelyVisible == true)
        {
            HideShelf();
            return;
        }
        if (_lastAutoCollapseTick > 0
            && Environment.TickCount64 - _lastAutoCollapseTick <= TrayToggleDebounceMs)
        {
            _lastAutoCollapseTick = 0;
            return;
        }
        ShowShelfNoActivate();
    }

    public void ShowShelfNoActivate()
    {
        _lastAutoCollapseTick = 0;
        _shelf?.Present();
    }
    public void HideShelf() => _shelf?.Collapse();
    public void ShutdownApplication() => _shutdownCallback();

    private void ShowTrayContextMenu(int screenX, int screenY)
    {
        if (_disposed) return;

        if (_trayContextMenu != null)
        {
            _trayContextMenu.IsOpen = false;
            _trayContextMenu = null;
        }

        Window host = EnsureTrayMenuHost();
        var resources = new ResourceDictionary();
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/LocalSendShelf.UI;component/Fluent.xaml", UriKind.Relative)
        });
        WindowTheme.ApplyResources(resources);

        var menu = new ContextMenu
        {
            Resources = resources,
            PlacementTarget = host,
            Placement = PlacementMode.AbsolutePoint,
            StaysOpen = false
        };

        menu.Items.Add(CreateTrayMenuItem("\uE8A7", UiStrings.T("显示 / 隐藏面板", "Show / Hide Shelf"), ToggleShelfVisibility));
        menu.Items.Add(CreateTrayMenuItem("\uE8B7", UiStrings.T("打开接收文件夹", "Open Receive Folder"), OpenReceiveFolder));
        menu.Items.Add(CreateTrayMenuItem("\uE713", UiStrings.T("设置…", "Settings…"), OpenSettingsDialog));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateTrayMenuItem(
            "\uE7E8",
            UiStrings.T("退出", "Exit"),
            ShutdownApplication,
            dangerStyle: resources["DangerMenuItem"] as Style));

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_trayContextMenu, menu))
                _trayContextMenu = null;
            if (_trayMenuHost is { IsVisible: true })
                _trayMenuHost.Hide();
        };

        _trayContextMenu = menu;

        var (dipX, dipY) = ConvertScreenPixelsToDip(screenX, screenY);
        host.Left = dipX;
        host.Top = dipY;
        if (!host.IsVisible)
            host.Show();

        nint hostHwnd = new WindowInteropHelper(host).EnsureHandle();
        _ = SetForegroundWindow(hostHwnd);

        menu.HorizontalOffset = dipX;
        menu.VerticalOffset = dipY;
        menu.IsOpen = true;
    }

    private Window EnsureTrayMenuHost()
    {
        if (_trayMenuHost != null)
            return _trayMenuHost;

        _trayMenuHost = new Window
        {
            Width = 1,
            Height = 1,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000
        };
        new WindowInteropHelper(_trayMenuHost).EnsureHandle();
        return _trayMenuHost;
    }

    private static MenuItem CreateTrayMenuItem(string glyph, string header, Action onClick, Style? dangerStyle = null)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12,
            Width = 14,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var item = new MenuItem
        {
            Header = header,
            Icon = icon
        };
        if (dangerStyle != null)
            item.Style = dangerStyle;
        item.Click += (_, _) => onClick();
        return item;
    }

    private static (double DipX, double DipY) ConvertScreenPixelsToDip(int screenX, int screenY)
    {
        var pt = new NativePoint { X = screenX, Y = screenY };
        nint monitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
        if (monitor != 0 &&
            GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 &&
            dpiX > 0 && dpiY > 0)
        {
            return (screenX * 96.0 / dpiX, screenY * 96.0 / dpiY);
        }

        uint systemDpi = GetDpiForSystem();
        double scale = (systemDpi > 0 ? systemDpi : 96u) / 96.0;
        return (screenX / scale, screenY / scale);
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint MdtEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, uint dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    internal void OpenReceiveFolder()
    {
        if (_directory == null) { OpenSettingsDialog(); return; }
        try { _fileSafetyService.OpenFolder(_directory); }
        catch (Exception)
        {
            string message = UiStrings.T("无法打开接收文件夹，请检查目录", "Unable to open receive folder. Please check the path.");
            if (_shelf?.IsVisible == true) _shelf.Notify(message);
            else _trayService.ShowSubtleBalloonIfNeeded(AppConstants.AppName, message);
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
        _dialog = new SettingsWindow(
            _settings,
            _directory,
            DetectDirectory,
            _localSendDiscovery.GetSystemDownloadsDirectory,
            Save,
            _windowIntegration);
        _dialog.Closed += (_, _) => _dialog = null;
        if (_shelf?.IsPinned == false) HideShelf();
        _dialog.Show();
    }

    private void Save(AppSettings next, string path)
    {
        _sweep?.Cancel();
        var previous = _directory;
        var previousIncludeNonImage = _settings.IncludeNonImageFiles;
        var previousGroupLivePhotos = _settings.GroupLivePhotos;
        bool changed = previous == null || !string.Equals(NormalizeDir(previous), NormalizeDir(path), StringComparison.OrdinalIgnoreCase);
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Unable to locate application executable.");
        bool startupApplied = false;
        try
        {
            _fileWatcher.SetIncludeNonImageFiles(next.IncludeNonImageFiles);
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
            _fileWatcher.SetIncludeNonImageFiles(previousIncludeNonImage);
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
        _settings = next;
        UiStrings.SetLanguage(next.UiLanguage);
        _trayService.RefreshLabels();
        _session.RefreshLocalization();
        _shelf?.ApplyLocalization();

        bool unfolded = false;
        if (!changed && previousGroupLivePhotos && !next.GroupLivePhotos)
        {
            var unfoldedMovs = _session.SplitAllLivePhotos();
            if (unfoldedMovs.Count > 0)
            {
                unfolded = true;
                foreach (var mov in unfoldedMovs)
                    _hiddenRecycleItems.Remove(mov.Item.OriginalPath);
                RunBackground(async token =>
                {
                    foreach (var mov in unfoldedMovs)
                        await _jobs.Writer.WriteAsync(mov, token);
                });
            }
        }

        if (changed || !IsAutoRecycleActive(next))
        {
            _hiddenRecycleItems.Clear();
            if (changed)
            {
                _session.Clear();
                // Repairing a missing watcher must preserve matching entries from disk.
                if (previous == null)
                    RestorePersistedSession();
                else
                    _sessionLoadedForActiveDirectory = true;
            }
            if (!FlushSessionSnapshotSynchronously())
            {
                _trayService.ShowSubtleBalloonIfNeeded(
                    AppConstants.AppName,
                    UiStrings.T("本地记录保存失败，请检查磁盘权限。", "Failed to save shelf history. Please check disk permissions."));
            }
        }
        else if (unfolded)
        {
            PersistSessionSnapshot();
        }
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

    private void OnArrived(object? sender, FileArrivedEventArgs file)
    {
        if (_disposed || !AppConstants.IsSupportedShelfFile(file.FilePath, _settings.IncludeNonImageFiles))
            return;

        if (_arrivals.Writer.TryWrite(file))
            return;

        var token = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try { await _arrivals.Writer.WriteAsync(file, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Trace.TraceWarning("入队新文件失败：{0}", ex.Message); }
        });
    }

    private async Task PumpArrivals(CancellationToken token)
    {
        var reader = _arrivals.Reader;
        while (await reader.WaitToReadAsync(token))
        {
            await Task.Delay(50, token);
            var files = new List<PersistedShelfEntry>();
            while (files.Count < 128 && reader.TryRead(out var file)) files.Add(CaptureArrival(file));
            var photos = await _dispatcher.InvokeAsync(() =>
            {
                _sweep?.Cancel(); // A new arrival may reuse a path from the sweep snapshot.
                if (!_sessionLoadedForActiveDirectory)
                    TryRecoverSessionForActiveDirectory(out _);
                var eligible = files.Where(f => InActiveDirectory(f.OriginalPath)).ToList();
                var added = _session.Add(
                    eligible,
                    _settings.BatchWindowSeconds,
                    _settings.GroupLivePhotos,
                    out bool mutated,
                    out var mutatedExisting);
                if (mutated)
                {
                    foreach (var entry in eligible)
                        _hiddenRecycleItems.Remove(entry.OriginalPath);
                    foreach (var photo in added)
                    {
                        _hiddenRecycleItems.Remove(photo.Item.OriginalPath);
                        if (photo.Item.IsLivePhoto && !string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath))
                            _hiddenRecycleItems.Remove(photo.Item.LivePhotoVideoPath);
                    }
                    if (_session.ActiveFilter != ShelfFileCategory.All)
                    {
                        bool matchesActiveFilter = added.Count > 0
                            ? added.Any(p => p.Item.Category == _session.ActiveFilter)
                            : mutatedExisting.Count > 0
                                ? mutatedExisting.Any(p => p.Item.Category == _session.ActiveFilter)
                                : eligible.Any(e => AppConstants.GetFileCategory(Path.GetExtension(e.OriginalPath)) == _session.ActiveFilter);
                        if (!matchesActiveFilter)
                            _session.SetFilter(ShelfFileCategory.All);
                    }
                    PersistSessionSnapshot();
                    Refresh();
                    if (added.Count != 0 &&
                        _settings.AutoPopupOnArrival &&
                        (!_settings.SuppressPopupInFullscreen || !_windowIntegration.IsFullscreenAppActive()))
                        ShowShelfNoActivate();
                }
                return added;
            }, DispatcherPriority.Background, token);

            foreach (var photo in photos) await _jobs.Writer.WriteAsync(photo, token);
        }
    }

    private static BitmapImage LoadFrozenBitmap(string filePath)
    {
        var preview = new BitmapImage();
        using (var stream = File.OpenRead(filePath))
        {
            preview.BeginInit();
            preview.CacheOption = BitmapCacheOption.OnLoad;
            preview.StreamSource = stream;
            preview.EndInit();
        }
        preview.Freeze();
        return preview;
    }

    private async Task Decode(CancellationToken token)
    {
        await foreach (var photo in _jobs.Reader.ReadAllAsync(token))
        {
            if (!photo.Item.IsImage)
            {
                string? previewPath = null;
                ShellPreviewKind previewKind = ShellPreviewKind.None;
                BitmapImage? preview = null;
                try
                {
                    var resultWithKind = await _fileSafetyService.TryExtractShellPreviewWithKindAsync(
                        photo.Item.OriginalPath, _cacheDirectory, 256, token);
                    if (resultWithKind != null &&
                        !string.IsNullOrWhiteSpace(resultWithKind.PreviewPath) &&
                        File.Exists(resultWithKind.PreviewPath))
                    {
                        previewPath = resultWithKind.PreviewPath;
                        previewKind = resultWithKind.Kind;
                        preview = LoadFrozenBitmap(previewPath);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Trace.TraceWarning("提取文件预览失败：{0}", ex.Message);
                    previewPath = null;
                    previewKind = ShellPreviewKind.None;
                    preview = null;
                }

                await _updates.Writer.WriteAsync(() => photo.SetFilePreview(previewPath, preview, previewKind), token);

                if (AppConstants.IsVideoExtension(photo.Item.Extension) || AppConstants.IsPdfExtension(photo.Item.Extension))
                {
                    try
                    {
                        var metadata = await _fileSafetyService.TryExtractMediaMetadataAsync(photo.Item.OriginalPath, token);
                        if (metadata != null)
                            await _updates.Writer.WriteAsync(() => photo.ApplyMediaMetadata(metadata), token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        Trace.TraceWarning("提取媒体元信息失败：{0}", ex.Message);
                    }
                }
                continue;
            }

            ThumbnailResult? result = null;
            try
            {
                result = await _imagePipeline.GetOrCreateThumbnailAndWarmupAsync(
                    photo.Item.OriginalPath, 320, _settings.HeicJpegQuality, token);
                var preview = LoadFrozenBitmap(result.ThumbnailPath);
                await _updates.Writer.WriteAsync(() => photo.SetPreview(result, preview), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Trace.TraceWarning("无法加载预览：{0}", ex.Message);
                await _updates.Writer.WriteAsync(() => photo.SetPreview(null, null), token);
            }
            // If fallback decoder already populated the compatible JPEG in the same pass, skip redundant warmup.
            // Never await on _warmups so background conversion cannot backpressure decoding or new arrivals.
            if (photo.Item.IsHeic && result?.UsedFallbackDecoder != true)
                _warmups.Writer.TryWrite(photo);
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

    private static bool OriginalMissing(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    internal async Task<(string[] Paths, int MissingCount, int FailedCount)> PrepareDrag(PhotoViewModel[] photos)
    {
        var token = _lifetime.Token;
        var results = await Task.Run(() => Task.WhenAll(photos.Select(async p =>
        {
            string original = p.Item.OriginalPath;
            try
            {
                if (OriginalMissing(original)) return (Path: (string?)null, Missing: true);
                string path = await Compatible(p, token);
                if (File.Exists(path)) return (Path: (string?)path, Missing: false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Trace.TraceWarning("准备拖拽文件失败：{0}", ex.Message);
            }
            return (Path: (string?)null, Missing: OriginalMissing(original));
        })), token);

        if (!photos.All(_session.Contains)) return ([], 0, 0);
        string[] ready = results.Select(r => r.Path).OfType<string>().ToArray();
        int missing = results.Count(r => r.Missing);
        return (ready, missing, photos.Length - ready.Length - missing);
    }

    internal void StartDrag(string[] paths) => _dragDropService.StartFileDrag(paths);

    internal async Task Copy(PhotoViewModel photo)
    {
        var token = _lifetime.Token;
        if (!photo.Item.IsImage)
        {
            await _clipboardService.CopyFilesAsync([photo.Item.OriginalPath], token);
            TriggerJustCopiedFeedback(photo);
            NotifyShelf(UiStrings.T("已复制文件", "File copied"));
            return;
        }

        string path = await Task.Run(() => Compatible(photo, token), token);
        await _clipboardService.CopyImageFromFileAsync(path, token);
        TriggerJustCopiedFeedback(photo);
        NotifyShelf(UiStrings.T("已复制，可直接粘贴到微信 / AI / 网页", "Copied — paste directly into chat / AI / web"));
    }

    private void TriggerJustCopiedFeedback(PhotoViewModel photo)
    {
        int version = photo.BeginCopiedFeedback();
        var duration = JustCopiedFeedbackDuration;
        var token = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(duration, token).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed)
                        photo.EndCopiedFeedback(version);
                }, DispatcherPriority.Background, token);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    internal void Reveal(PhotoViewModel photo) => _fileSafetyService.RevealInExplorer(photo.Item.OriginalPath);

    internal void TogglePin(PhotoViewModel photo)
    {
        if (!_session.Contains(photo)) return;
        _sweep?.Cancel();
        if (!_sessionLoadedForActiveDirectory && !TryRecoverSessionForActiveDirectory(out bool ioLocked))
        {
            _shelf?.Notify(ioLocked
                ? UiStrings.T("本地记录文件正被占用，请稍后重试", "Shelf history is in use. Please try again.")
                : UiStrings.T("本地记录暂未就绪，请检查接收目录后重试", "Shelf history is not ready. Please check the receive folder."));
            return;
        }
        if (!_session.Contains(photo)) return;
        photo.TogglePin();
        if (!FlushSessionSnapshotSynchronously())
        {
            photo.TogglePin();
            _shelf?.Notify(photo.Item.IsPinned
                ? UiStrings.T("本地记录保存失败，取消钉住未生效，请重试", "Failed to save history; unpin did not take effect.")
                : UiStrings.T("本地记录保存失败，钉住未生效，请重试", "Failed to save history; pin did not take effect."));
            return;
        }
        _shelf?.Notify(photo.Item.IsPinned
            ? UiStrings.T("已钉住，定时移出和清理都会跳过此文件", "Pinned — skipped by auto-dismiss and auto-recycle")
            : UiStrings.T("已取消钉住", "Unpinned"));
    }

    internal async Task Remove(PhotoViewModel[] photos, bool recycle)
    {
        _sweep?.Cancel();
        if (!recycle)
        {
            var selected = photos.Where(_session.Contains).ToArray();
            if (selected.Length == 0) return;
            if (!_sessionLoadedForActiveDirectory && !TryRecoverSessionForActiveDirectory(out bool ioLocked))
            {
                _shelf?.Notify(ioLocked
                    ? UiStrings.T("本地记录文件正被占用，移出未生效，请稍后重试", "Shelf history is in use; remove did not take effect.")
                    : UiStrings.T("本地记录暂未就绪，移出未生效，请重试", "Shelf history is not ready; remove did not take effect."));
                return;
            }
            selected = selected.Where(_session.Contains).ToArray();
            if (selected.Length == 0) return;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var photo in selected)
            {
                paths.Add(photo.Item.OriginalPath);
                if (photo.Item.IsLivePhoto && !string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath))
                    paths.Add(photo.Item.LivePhotoVideoPath);
            }

            // Commit the proposed snapshot before changing rows or revoking in-memory eligibility.
            if (!FlushSessionSnapshotSynchronously(paths))
            {
                NotifyShelf(UiStrings.T("本地记录保存失败，移出未生效，请重试", "Failed to save history; remove did not take effect."));
                return;
            }
            foreach (var path in paths) _hiddenRecycleItems.Remove(path);
            _session.Remove(selected);
            Refresh();
            NotifyShelf(UiStrings.T("已移出架子，原文件保留在接收文件夹", "Removed from shelf — original files kept"));
            return;
        }
        var token = _lifetime.Token;
        var removed = new List<PhotoViewModel>();
        var promotedCompanions = new List<PhotoViewModel>();
        int recycledCount = 0;
        int alreadyGoneCount = 0;
        bool partialFailure = false;
        foreach (var photo in photos)
        {
            if (!_session.Contains(photo)) continue;
            bool stillExists = File.Exists(photo.Item.OriginalPath);
            string? companionPath = photo.Item.IsLivePhoto ? photo.Item.LivePhotoVideoPath : null;
            bool companionExists = !string.IsNullOrWhiteSpace(companionPath) && File.Exists(companionPath);

            if (!stillExists && !companionExists)
            {
                removed.Add(photo);
                alreadyGoneCount++;
                continue;
            }

            bool stillOk = !stillExists;
            bool companionOk = !companionExists;
            bool anyRecycled = false;
            try
            {
                if (stillExists)
                {
                    stillOk = await _fileSafetyService.MoveToRecycleBinAsync(photo.Item.OriginalPath, token);
                    anyRecycled |= stillOk;
                }
                if (companionExists && companionPath != null)
                {
                    companionOk = await _fileSafetyService.MoveToRecycleBinAsync(companionPath, token);
                    anyRecycled |= companionOk;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            { Trace.TraceWarning("回收失败：{0}", ex.Message); }

            if (stillOk && companionOk)
            {
                removed.Add(photo);
                if (anyRecycled) recycledCount++;
                else alreadyGoneCount++;
            }
            else if (stillOk && !companionOk)
            {
                if (photo.Item.IsLivePhoto &&
                    !string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath) &&
                    File.Exists(photo.Item.LivePhotoVideoPath))
                {
                    var promoted = _session.PromoteSurvivingLivePhotoCompanion(photo);
                    if (promoted != null)
                    {
                        _hiddenRecycleItems.Remove(promoted.Item.OriginalPath);
                        promotedCompanions.Add(promoted);
                    }
                }
                removed.Add(photo);
                if (anyRecycled) recycledCount++;
                partialFailure = true;
            }
            else if (!stillOk && companionOk && photo.Item.IsLivePhoto && !string.IsNullOrWhiteSpace(companionPath))
            {
                _hiddenRecycleItems.Remove(companionPath);
                photo.DetachLivePhotoVideo();
                partialFailure = true;
            }
        }
        foreach (var photo in removed)
        {
            _hiddenRecycleItems.Remove(photo.Item.OriginalPath);
            if (photo.Item.IsLivePhoto && !string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath))
                _hiddenRecycleItems.Remove(photo.Item.LivePhotoVideoPath);
        }
        _session.Remove(removed);
        PersistSessionSnapshot();
        if (promotedCompanions.Count > 0)
        {
            RunBackground(async ct =>
            {
                foreach (var mov in promotedCompanions)
                    await _jobs.Writer.WriteAsync(mov, ct);
            });
        }
        string message;
        if (!partialFailure && removed.Count == photos.Length && alreadyGoneCount == 0)
            message = UiStrings.T("已移入 Windows 回收站", "Moved to Windows Recycle Bin");
        else if (!partialFailure && removed.Count == photos.Length && recycledCount == 0)
            message = UiStrings.T("原文件已不在原位置（可能被其他工具移走），已从架子移出", "Original files were already moved — removed from shelf");
        else if (!partialFailure && removed.Count == photos.Length)
            message = UiStrings.T($"已将 {recycledCount} 项移入回收站，其余原文件已不在原位置", $"Recycled {recycledCount} item(s); others were already moved");
        else
            message = UiStrings.T("部分原文件正被占用或无法移入回收站，已保留", "Some files are in use and could not be recycled");
        Refresh();
        NotifyShelf(message);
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

            await RunAutoRecycleSweepOnceAsync(token);
        } while (await timer.WaitForNextTickAsync(token));
    }

    internal async Task RunAutoRecycleSweepOnceAsync(CancellationToken token)
    {
        using var sweep = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var (visibleSnapshot, hiddenSnapshot, active, settings) = await _dispatcher.InvokeAsync(() =>
            {
                _sweep = sweep;
                var currentSettings = _settings;
                // The safety service needs pinned entries to veto their entire path group,
                // and visible items whose companion .MOV has a valid file identity.
                var vis = _session.Tracked.Where(p =>
                    p.Item.IsPinned ||
                    HasFileIdentity(p.Item.FileIdentityKey, p.Item.FileLastWriteUtcTicks) ||
                    (p.Item.IsLivePhoto && HasFileIdentity(p.Item.LivePhotoVideoIdentityKey, p.Item.LivePhotoVideoLastWriteUtcTicks)))
                    .ToArray();
                var hid = _hiddenRecycleItems.Values.ToArray();
                return (vis, hid, IsAutoRecycleActive(currentSettings), currentSettings);
            }, DispatcherPriority.Background, token);
            if (!active || sweep.IsCancellationRequested) return;
            var visibleStills = visibleSnapshot
                .Where(p => p.Item.IsPinned || HasFileIdentity(p.Item.FileIdentityKey, p.Item.FileLastWriteUtcTicks))
                .Select(p => p.Item);
            var visibleCompanions = visibleSnapshot
                .Where(p => p.Item.IsLivePhoto && (p.Item.IsPinned ||
                    HasFileIdentity(p.Item.LivePhotoVideoIdentityKey, p.Item.LivePhotoVideoLastWriteUtcTicks)))
                .Select(p => CreateLivePhotoCompanionItem(p.Item, p.Batch.Id))
                .OfType<ShelfItem>();
            var items = visibleStills.Concat(visibleCompanions).Concat(hiddenSnapshot).ToArray();
            if (items.Length == 0) return;
            if (await _fileSafetyService.RunAutoRecycleSweepAsync(items, settings, sweep.Token) > 0)
            {
                var missingVisible = visibleSnapshot.Where(p => !p.Item.IsPinned && !File.Exists(p.Item.OriginalPath)).ToArray();
                var survivingCompanions = missingVisible
                    .Where(p => p.Item.IsLivePhoto
                        && !string.IsNullOrWhiteSpace(p.Item.LivePhotoVideoPath)
                        && File.Exists(p.Item.LivePhotoVideoPath))
                    .ToArray();
                var detachedCompanions = visibleSnapshot
                    .Where(p => !p.Item.IsPinned
                        && p.Item.IsLivePhoto
                        && File.Exists(p.Item.OriginalPath)
                        && !string.IsNullOrWhiteSpace(p.Item.LivePhotoVideoPath)
                        && !File.Exists(p.Item.LivePhotoVideoPath))
                    .ToArray();
                var missingHidden = hiddenSnapshot.Where(i => !i.IsPinned && !File.Exists(i.OriginalPath)).ToArray();
                var promotedCompanions = new List<PhotoViewModel>();
                await _dispatcher.InvokeAsync(() =>
                {
                    if (sweep.IsCancellationRequested) return;
                    foreach (var photo in survivingCompanions)
                    {
                        if (_session.Contains(photo)
                            && photo.Item.IsLivePhoto
                            && !string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath)
                            && File.Exists(photo.Item.LivePhotoVideoPath))
                        {
                            var promoted = _session.PromoteSurvivingLivePhotoCompanion(photo);
                            if (promoted != null)
                            {
                                _hiddenRecycleItems.Remove(promoted.Item.OriginalPath);
                                promotedCompanions.Add(promoted);
                            }
                        }
                    }
                    _session.Remove(missingVisible);
                    foreach (var photo in detachedCompanions)
                    {
                        if (_session.Contains(photo) && photo.Item.IsLivePhoto)
                            photo.DetachLivePhotoVideo();
                    }
                    foreach (var item in missingHidden)
                        if (_hiddenRecycleItems.GetValueOrDefault(item.OriginalPath) == item)
                            _hiddenRecycleItems.Remove(item.OriginalPath);
                    PersistSessionSnapshot();
                    Refresh();
                }, DispatcherPriority.Background, token);
                if (promotedCompanions.Count > 0)
                {
                    RunBackground(async ct =>
                    {
                        foreach (var mov in promotedCompanions)
                            await _jobs.Writer.WriteAsync(mov, ct);
                    });
                }
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        { Trace.TraceWarning("原图清理中止：{0}", ex.Message); }
        finally
        {
            if (!token.IsCancellationRequested) await _dispatcher.InvokeAsync(() => _sweep = null);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FlushSessionSnapshotSynchronously();
        _lifetime.Cancel();
        _fileWatcher.ImageArrived -= OnArrived;
        _trayService.PrimaryClick -= Toggle;
        _trayService.OpenFolderRequested -= OpenFolder;
        _trayService.OpenSettingsRequested -= OpenSettings;
        _trayService.ExitRequested -= Exit;
        _trayService.ContextMenuRequested -= OnTrayContextMenuRequested;
        if (_trayContextMenu != null)
        {
            _trayContextMenu.IsOpen = false;
            _trayContextMenu = null;
        }
        _trayMenuHost?.Close();
        _trayMenuHost = null;
        _fileWatcher.Dispose();
        _trayService.Dispose();
        _dialog?.Close();
        _shelf?.Collapse(immediate: true);
        _shelf?.Close();
        _shelf = null;
    }
}
