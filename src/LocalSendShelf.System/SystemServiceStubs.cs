using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.System;

public sealed class LocalSendDiscoveryService : ILocalSendDiscoveryService
{
    public LocalSendDirectoryProbeResult DetectReceiveDirectory()
        => throw new NotImplementedException("To be implemented by System Agent.");
}

public sealed class FileWatcherService : IFileWatcherService
{
    public event EventHandler<FileArrivedEventArgs>? ImageArrived;
    public string? CurrentDirectory => null;

    public void Start(string directoryPath)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void Stop() { }
    public void Dispose() { }
}

public sealed class TrayService : ITrayService
{
    public event EventHandler? PrimaryClick;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? ExitRequested;

    public void Initialize()
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void UpdateStatusTooltip(string text) { }
    public void ShowSubtleBalloonIfNeeded(string title, string message) { }
    public void Dispose() { }
}

public sealed class WindowIntegrationService : IWindowIntegrationService
{
    public void ConfigureShelfWindow(nint hwnd)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void ShowNoActivate(nint hwnd)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void HideWindow(nint hwnd)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void ApplyWin11Backdrop(nint hwnd, bool darkMode)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public bool IsSystemDarkModeEnabled() => false;

    public (double Left, double Top) ComputeBottomRightAnchor(
        nint hwnd,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip = 12)
        => (0, 0);

    public bool IsFullscreenAppActive() => false;
}

public sealed class DragDropService : IDragDropService
{
    public bool StartFileDrag(IReadOnlyList<string> filePaths)
        => throw new NotImplementedException("To be implemented by System Agent.");
}

public sealed class ClipboardService : IClipboardService
{
    public Task CopyImageForWebAndSocialAsync(
        string compatibleFilePath,
        byte[] pngBytes,
        CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by System Agent.");
}

public sealed class FileSafetyService : IFileSafetyService
{
    public Task<bool> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public Task<int> RunAutoRecycleSweepAsync(
        IEnumerable<ShelfItem> trackedItems,
        AppSettings settings,
        CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void SetLaunchAtStartup(bool enabled, string executablePath)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void RevealInExplorer(string filePath)
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void OpenFolder(string directoryPath)
        => throw new NotImplementedException("To be implemented by System Agent.");
}

public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly string _settingsFilePath;

    public JsonSettingsStore()
        : this(AppConstants.GetDefaultSettingsFilePath())
    {
    }

    public JsonSettingsStore(string settingsFilePath)
    {
        _settingsFilePath = settingsFilePath;
    }

    public AppSettings Load()
        => throw new NotImplementedException("To be implemented by System Agent.");

    public void Save(AppSettings settings)
        => throw new NotImplementedException("To be implemented by System Agent.");
}
