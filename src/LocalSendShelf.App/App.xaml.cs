using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
    private const string SingleInstanceMutexName = "Local\\LocalSendShelf_SingleInstance_Mutex";
    private const string ActivateEventName = "Local\\LocalSendShelf_Activate_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEventSlim? _shutdownEvent;
    private Thread? _activationListenerThread;
    private bool _ownsMutex;
    private IShelfShellCoordinator? _coordinator;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

        bool isFirstLaunch = !File.Exists(AppConstants.GetDefaultSettingsFilePath());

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

        StartActivationListener();
        _coordinator.Start();

        if (isFirstLaunch)
        {
            // Give first-time users immediate visual confirmation instead of hiding silently in the collapsed tray.
            trayService.ShowSubtleBalloonIfNeeded(
                "LocalSend Shelf 已启动",
                "已常驻右下角托盘；用手机 LocalSend 传图或单击托盘图标即可打开面板。");
            _coordinator.ShowShelfNoActivate();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _shutdownEvent?.Set();
            if (_activationListenerThread is { IsAlive: true })
                _activationListenerThread.Join(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Best-effort listener shutdown.
        }

        try
        {
            _coordinator?.Dispose();
        }
        finally
        {
            _activateEvent?.Dispose();
            _shutdownEvent?.Dispose();
            if (_ownsMutex)
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            }
            _singleInstanceMutex?.Dispose();
        }

        base.OnExit(e);
    }

    private void StartActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _shutdownEvent = new ManualResetEventSlim(false);
            var waitHandles = new WaitHandle[] { _activateEvent, _shutdownEvent.WaitHandle };

            _activationListenerThread = new Thread(() =>
            {
                try
                {
                    while (WaitHandle.WaitAny(waitHandles) == 0)
                    {
                        Dispatcher.BeginInvoke(() => _coordinator?.ShowShelfNoActivate());
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Exiting normally.
                }
            })
            {
                IsBackground = true,
                Name = "LocalSendShelf-SingleInstance-Activation"
            };
            _activationListenerThread.Start();
        }
        catch (Exception ex)
        {
            LogCrash("ActivationListener", ex);
        }
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
            existing.Set();
        }
        catch
        {
            // Primary instance may still be starting up or shutting down.
        }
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

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("Task", e.Exception);
        e.SetObserved();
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
