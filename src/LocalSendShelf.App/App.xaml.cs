using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Image;
using LocalSendShelf.System;
using LocalSendShelf.UI;

namespace LocalSendShelfHost;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\LocalSendShelf_SingleInstance_Mutex";
    private const string ActivateEventName = "Local\\LocalSendShelf_Activate_Event";
    private const long MaxCrashLogBytes = 1024 * 1024;

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEventSlim? _shutdownEvent;
    private Thread? _activationListenerThread;
    private bool _ownsMutex;
    private volatile bool _startupCompleted;
    private IShelfShellCoordinator? _coordinator;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            if (!AcquireSingleInstanceOrSignalExisting())
            {
                Shutdown();
                return;
            }

            string settingsPath = AppConstants.GetDefaultSettingsFilePath();
            bool isFirstLaunch = !File.Exists(settingsPath);

            var imagePipeline = new ImagePipelineService();
            var localSendDiscovery = new LocalSendDiscoveryService();
            var fileWatcher = new FileWatcherService();
            var trayService = new TrayService();
            var windowIntegration = new WindowIntegrationService();
            var dragDropService = new DragDropService();
            var clipboardService = new ClipboardService();
            var fileSafetyService = new FileSafetyService();
            var settingsStore = new JsonSettingsStore();

            var initialSettings = settingsStore.Load();
            UiStrings.SetLanguage(initialSettings.UiLanguage);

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
            _startupCompleted = true;

            if (isFirstLaunch)
            {
                // Persist default settings immediately so future launches do not repeatedly show first-run onboarding.
                try
                {
                    settingsStore.Save(initialSettings);
                }
                catch (Exception ex)
                {
                    LogCrash("InitialSettingsSave", ex);
                }

                trayService.ShowSubtleBalloonIfNeeded(
                    UiStrings.T("LocalSend Shelf 已启动", "LocalSend Shelf is running"),
                    UiStrings.T(
                        "已常驻右下角托盘；用手机 LocalSend 传图/文件或单击托盘图标即可打开面板。",
                        "Quietly docked in your system tray. Send files from LocalSend or click the tray icon anytime."));
                _coordinator.ShowShelfNoActivate();
            }
        }
        catch (Exception ex)
        {
            LogCrash("Startup", ex);
            Shutdown(1);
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

        // Dispose activation handle BEFORE coordinator disposal so any instance launched during the shutdown
        // window sees OpenExisting fail and waits cleanly on the mutex instead of exiting alongside us.
        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;

        try
        {
            _coordinator?.Dispose();
        }
        finally
        {
            _shutdownEvent?.Dispose();
            if (_ownsMutex)
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            _singleInstanceMutex?.Dispose();
        }

        base.OnExit(e);
    }

    private bool AcquireSingleInstanceOrSignalExisting()
    {
        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            if (createdNew)
            {
                _ownsMutex = true;
                return true;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            // Another instance running at a higher integrity level owns the mutex.
            LogCrash("SingleInstanceAcl", ex);
            SignalExistingInstance();
            return false;
        }

        // Another instance currently owns the mutex: try waking it first.
        if (SignalExistingInstance())
            return false;

        // Activation event was not available (existing instance may be shutting down).
        // Wait briefly to inherit the mutex cleanly instead of letting both instances exit.
        try
        {
            if (_singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(3)))
            {
                _ownsMutex = true;
                return true;
            }
        }
        catch (AbandonedMutexException)
        {
            _ownsMutex = true;
            return true;
        }
        catch (Exception ex)
        {
            LogCrash("SingleInstanceWait", ex);
        }

        // Retry signaling once more in case the primary instance just finished creating its listener.
        SignalExistingInstance();
        return false;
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

    private static bool SignalExistingInstance()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
            existing.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI", e.Exception);
        e.Handled = true;
        if (!_startupCompleted)
        {
            Shutdown(1);
        }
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

            if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxCrashLogBytes)
            {
                string rotated = Path.Combine(dir, "crash.log.old");
                File.Move(logPath, rotated, overwrite: true);
            }

            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] [{source}] {ex}{Environment.NewLine}");
        }
        catch
        {
            // Never crash while logging a crash.
        }
    }
}
