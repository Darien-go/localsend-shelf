using System.Threading;
using System.Windows;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Image;
using LocalSendShelf.System;
using LocalSendShelf.UI;

namespace LocalSendShelfHost;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private IShelfShellCoordinator? _coordinator;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\LocalSendShelf_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        var imagePipeline = new ImagePipelineService();
        var localSendDiscovery = new LocalSendDiscoveryService();
        var fileWatcher = new FileWatcherService();
        var trayService = new TrayService();
        var windowIntegration = new WindowIntegrationService();
        var dragDropService = new DragDropService();
        var clipboardService = new ClipboardService();
        var fileSafetyService = new FileSafetyService();
        var settingsStore = new JsonSettingsStore();

        _coordinator = new ShelfShellCoordinator(
            imagePipeline,
            localSendDiscovery,
            fileWatcher,
            trayService,
            windowIntegration,
            dragDropService,
            clipboardService,
            fileSafetyService,
            settingsStore,
            () => Dispatcher.Invoke(Shutdown));

        _coordinator.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _coordinator?.Dispose();
        }
        finally
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }

        base.OnExit(e);
    }
}
