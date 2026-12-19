using LocalSendShelf.Core.Abstractions;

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

    public void Start()
        => throw new NotImplementedException("To be implemented by UI Agent.");

    public void ToggleShelfVisibility()
        => throw new NotImplementedException("To be implemented by UI Agent.");

    public void ShowShelfNoActivate()
        => throw new NotImplementedException("To be implemented by UI Agent.");

    public void HideShelf()
        => throw new NotImplementedException("To be implemented by UI Agent.");

    public void OpenSettingsDialog()
        => throw new NotImplementedException("To be implemented by UI Agent.");

    public void ShutdownApplication() => _shutdownCallback();

    public void Dispose()
    {
        _fileWatcher.Dispose();
        _trayService.Dispose();
    }
}
