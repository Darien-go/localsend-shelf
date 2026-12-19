using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Image;
using LocalSendShelf.System;
using LocalSendShelf.UI;

namespace LocalSendShelfHost;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private IShelfShellCoordinator? _coordinator;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        _singleInstanceMutex = new Mutex(true, "Local\\LocalSendShelf_SingleInstance_Mutex", out bool createdNew);
        _ownsMutex = createdNew;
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
            if (_ownsMutex)
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            }
            _singleInstanceMutex?.Dispose();
        }

        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI", e.Exception);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogCrash("Domain", ex);
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            string dir = AppConstants.GetDefaultAppDataDirectory();
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "crash.log");
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] [{source}] {ex}{Environment.NewLine}");
        }
        catch
        {
            // Never crash while logging a crash.
        }
    }
}
