using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Services;

namespace SkyVault.App;

public partial class App : Application
{
    public static MainViewModel ViewModel { get; private set; } = null!;
    public static MainWindow? MainAppWindow { get; private set; }

    private SystemTrayService? _trayService;
    private DeviceWatcherService? _deviceWatcher;
    public static bool IsExplicitExitRequested { get; set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            AppDiagnosticsLogger.LogError("AppDomain", "Unhandled Domain Exception", details: args.ExceptionObject?.ToString());
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppDiagnosticsLogger.LogWarning("TaskScheduler", "Unobserved Task Exception", details: args.Exception?.ToString());
            args.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        _trayService = new SystemTrayService();

        ViewModel = new MainViewModel(dispatcher, _trayService);
        MainAppWindow = new MainWindow(ViewModel);
        MainAppWindow.Activate();

        if (Program.InstanceGuard is { } guard)
        {
            guard.SecondInstanceActivated += (_, _) =>
            {
                dispatcher.TryEnqueue(() =>
                {
                    MainAppWindow?.RestoreFromTray();
                    ViewModel.RaiseToast(LocalizationService.Instance["SingleInstanceAlreadyRunningToast"]);
                });
            };
        }

        // Initialize tray & background services after window paints first frame
        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _trayService.Initialize();
            _trayService.OpenRequested += (_, _) =>
            {
                dispatcher.TryEnqueue(() => MainAppWindow?.RestoreFromTray());
            };

            _trayService.TogglePauseRequested += (_, _) =>
            {
                dispatcher.TryEnqueue(() => ViewModel.TogglePauseQueue());
            };

            _trayService.ExitApplicationRequested += (_, _) =>
            {
                dispatcher.TryEnqueue(() =>
                {
                    IsExplicitExitRequested = true;
                    CleanupServices();
                    _ = Task.Delay(1500).ContinueWith(_ => Environment.Exit(0));
                    MainAppWindow?.Close();
                    Exit();
                });
            };

            _deviceWatcher = new DeviceWatcherService();
            _deviceWatcher.RemovableDrivesChanged += async (_, wasAdded) =>
            {
                await ViewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
                if (wasAdded && ViewModel.PrimarySdCard is { } sd)
                {
                    var loc = LocalizationService.Instance;
                    _trayService.ShowNotification(
                        loc["SdDetectedTitle"],
                        loc.Format("SdDetectedBodyFormat", sd.DisplayTitle, sd.PendingClips, sd.SyncedClips));
                }
            };
            _deviceWatcher.Start();
        });

        // Kick off non-blocking background DB & timeline initialization
        _ = ViewModel.InitializeInBackgroundAsync();
    }

    public void CleanupServices()
    {
        _deviceWatcher?.Dispose();
        _trayService?.Dispose();
        Program.ReleaseInstanceGuard();
    }

    private static void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppDiagnosticsLogger.LogError("WinUI", $"Unhandled UI Exception: {e.Message}", ex: e.Exception);
        e.Handled = true;
        try
        {
            ViewModel?.RaiseToast(LocalizationService.Instance.Format("UiErrorToastFormat", e.Message));
        }
        catch
        {
        }
    }
}
