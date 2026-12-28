using LocalSendShelf.Core.Models;

namespace LocalSendShelf.Core.Abstractions;

public interface ILocalSendDiscoveryService
{
    LocalSendDirectoryProbeResult DetectReceiveDirectory();

    /// <summary>Resolve the user's actual Windows Downloads folder (respecting folder redirection via FOLDERID_Downloads).</summary>
    string GetSystemDownloadsDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}

public interface IFileWatcherService : IDisposable
{
    event EventHandler<FileArrivedEventArgs>? ImageArrived;
    string? CurrentDirectory { get; }
    void Start(string directoryPath);
    void Stop();
    void SetIncludeNonImageFiles(bool include) { }
}

public interface ITrayService : IDisposable
{
    event EventHandler? PrimaryClick;
    event EventHandler? OpenFolderRequested;
    event EventHandler? OpenSettingsRequested;
    event EventHandler? ExitRequested;
    event EventHandler<(int ScreenX, int ScreenY)>? ContextMenuRequested { add { } remove { } }

    void Initialize();
    void UpdateStatusTooltip(string text);
    void ShowSubtleBalloonIfNeeded(string title, string message);
    void RefreshLabels() { }
}

public interface IWindowIntegrationService
{
    /// <summary>Apply WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW and hook WM_MOUSEACTIVATE -> MA_NOACTIVATE.</summary>
    void ConfigureShelfWindow(nint hwnd);

    /// <summary>Show window without activating or stealing foreground focus.</summary>
    void ShowNoActivate(nint hwnd);

    /// <summary>Hide window cleanly via Win32 SW_HIDE.</summary>
    void HideWindow(nint hwnd);

    /// <summary>Apply Win11 rounded corners, dark/light immersive mode, and Acrylic backdrop.</summary>
    void ApplyWin11Backdrop(nint hwnd, bool darkMode);

    /// <summary>
    /// Apply clean Win11 DWM border color and optional dark titlebar caption color matching the app canvas
    /// without requesting ineffective Acrylic backdrops on non-activating shelf windows.
    /// </summary>
    void ApplyWindowChromePolish(nint hwnd, bool isMainShelf, uint borderColorRef, uint captionColorRef)
        => ApplyWin11Backdrop(hwnd, darkMode: true);

    /// <summary>Check whether Windows AppsUseLightTheme is dark mode.</summary>
    bool IsSystemDarkModeEnabled();

    /// <summary>Compute bottom-right anchor above taskbar in DIP coordinates, DPI-aware.</summary>
    (double Left, double Top) ComputeBottomRightAnchor(
        nint hwnd,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip = 12);

    /// <summary>
    /// Position the shelf window at the bottom-right work area of the tray monitor using exact physical pixels
    /// (immune to Per-Monitor mixed-DPI WPF Left/Top scaling drift) and show it without stealing focus.
    /// </summary>
    void PositionBottomRightAndShowNoActivate(
        nint hwnd,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip = 12)
        => ShowNoActivate(hwnd);

    /// <summary>Detect whether the foreground app is running in fullscreen/presentation/D3D exclusive mode.</summary>
    bool IsFullscreenAppActive();

    /// <summary>
    /// Return true when the mouse cursor is currently over any primary/secondary taskbar or the Windows 11
    /// system tray overflow flyout (NotifyIconOverflowWindow / TopLevelWindowForOverflowXamlIsland).
    /// </summary>
    bool IsCursorOverTaskbarOrTrayOverflow() => false;
}

public interface IDragDropService
{
    /// <summary>Initiate a native Windows OLE CF_HDROP drag operation for one or more files.</summary>
    bool StartFileDrag(IReadOnlyList<string> filePaths);
}

public interface IClipboardService
{
    /// <summary>Copy image prioritizing social/AI/web direct paste (PNG + CF_DIB, without CF_HDROP).</summary>
    Task CopyImageForWebAndSocialAsync(
        string compatibleFilePath,
        byte[] pngBytes,
        CancellationToken ct = default);

    /// <summary>
    /// Copy an image directly from a compatible local file path in a single decode pass (PNG + CF_DIB, serialized STA).
    /// </summary>
    Task CopyImageFromFileAsync(
        string imageFilePath,
        CancellationToken ct = default)
        => CopyImageForWebAndSocialAsync(imageFilePath, Array.Empty<byte>(), ct);

    /// <summary>Copy one or more files to the clipboard as a native CF_HDROP file drop list.</summary>
    Task CopyFilesAsync(
        IReadOnlyList<string> filePaths,
        CancellationToken ct = default)
        => Task.CompletedTask;
}

public interface IFileSafetyService
{
    /// <summary>Capture a stable local NTFS file identity (volume serial + file index) for safe re-verification; returns null if unavailable or reparse point.</summary>
    string? CaptureFileIdentity(string filePath) => null;

    /// <summary>
    /// Extract a Windows Shell thumbnail or file icon as a cached PNG for non-image files (e.g. MP4, MOV, PDF, DOCX).
    /// Returns null when unavailable; never throws on unsupported files.
    /// </summary>
    Task<string?> TryExtractShellPreviewAsync(
        string filePath,
        string cacheRootDirectory,
        int maxPixelSize = 256,
        CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// Extract a Windows Shell preview along with whether it is a true content thumbnail (e.g. video frame / PDF page)
    /// or a fallback system file icon, so the UI can render full-bleed thumbnails vs centered icons cleanly.
    /// </summary>
    async Task<ShellPreviewResult?> TryExtractShellPreviewWithKindAsync(
        string filePath,
        string cacheRootDirectory,
        int maxPixelSize = 256,
        CancellationToken ct = default)
    {
        string? path = await TryExtractShellPreviewAsync(filePath, cacheRootDirectory, maxPixelSize, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(path) ? null : new ShellPreviewResult(path, ShellPreviewKind.Icon);
    }

    /// <summary>
    /// Lightweight zero-heavy-dependency metadata probe: extracts video duration/dimensions via Windows Shell
    /// property system (IShellItem2) or PDF page count via bounded stream scanning without loading large files.
    /// </summary>
    Task<FileMediaMetadata?> TryExtractMediaMetadataAsync(
        string filePath,
        CancellationToken ct = default)
        => Task.FromResult<FileMediaMetadata?>(null);

    /// <summary>
    /// Safely open a non-executable local media/document file with its Windows default application.
    /// Rejects executables, scripts, shortcuts, disk images, and missing files; returns true when launched.
    /// </summary>
    bool OpenWithDefaultApp(string filePath) => false;

    /// <summary>Safely move a file into the Windows Recycle Bin (undoable, never permanent delete).</summary>
    Task<bool> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default);

    /// <summary>
    /// Run B-tier scheduled original-file recycle sweep ONLY when explicitly enabled AND confirmed by user,
    /// skipping pinned items and always using the Windows Recycle Bin.
    /// </summary>
    Task<int> RunAutoRecycleSweepAsync(
        IEnumerable<ShelfItem> trackedItems,
        AppSettings settings,
        CancellationToken ct = default);

    void SetLaunchAtStartup(bool enabled, string executablePath);
    void RevealInExplorer(string filePath);
    void OpenFolder(string directoryPath);
}

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}
