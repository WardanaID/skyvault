using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class UpdateProgressWindow : Window
{
    private static UpdateProgressWindow? _activeInstance;

    private readonly MainViewModel _viewModel;
    private readonly AppUpdateCheckResult _release;
    private CancellationTokenSource? _downloadCts;
    private bool _isBusy;
    private bool _handoffStarted;

    public static void ShowOrFocus(MainViewModel viewModel, AppUpdateCheckResult release)
    {
        if (_activeInstance is not null)
        {
            _activeInstance.Activate();
            return;
        }

        var win = new UpdateProgressWindow(viewModel, release);
        _activeInstance = win;
        win.StartUpdateFlow();
    }

    public UpdateProgressWindow(MainViewModel viewModel, AppUpdateCheckResult release)
    {
        _viewModel = viewModel;
        _release = release;
        InitializeComponent();

        ApplyThemeAndBackdrop();
        ConfigureWindowChrome();
        PopulateLocalizedText();
        ApplyDisplayScaling();

        RootGrid.Loaded += (_, _) => ApplyDisplayScaling();

        AppWindow.Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _downloadCts?.Cancel();
            if (ReferenceEquals(_activeInstance, this))
            {
                _activeInstance = null;
            }
        };
    }

    public void StartUpdateFlow()
    {
        Activate();
        _ = RunDownloadAndHandoffAsync();
    }

    private void ApplyThemeAndBackdrop()
    {
        string themeMode = _viewModel.Settings.ThemeMode;
        var theme = themeMode switch
        {
            "Light" => ElementTheme.Light,
            "System" => ElementTheme.Default,
            _ => ElementTheme.Dark
        };
        UiScaleHost.RequestedTheme = theme;
        RootGrid.RequestedTheme = theme;

        if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        }
        else if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
    }

    private void ApplyDisplayScaling()
    {
        UiScaleHost.ScaleFactor = UiScalingService.Instance.UiScaleFactor;
        UiScalingService.Instance.ApplyTextScaleToSubtree(RootGrid);
    }

    private void ConfigureWindowChrome()
    {
        Title = LocalizationService.Instance["UpdateWindowTitle"];

        double uiScale = UiScalingService.Instance.UiScaleFactor;
        int width = (int)Math.Round(520 * uiScale);
        int height = (int)Math.Round(372 * uiScale);
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            width = Math.Min(width, Math.Max(420, area.WorkArea.Width - 64));
            height = Math.Min(height, Math.Max(320, area.WorkArea.Height - 64));
        }
        catch
        {
        }
        AppWindow.Resize(new SizeInt32(width, height));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
        }

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SkyVault.ico");
        if (File.Exists(icoPath))
        {
            try { AppWindow.SetIcon(icoPath); } catch { }
        }

        // Center cleanly on the primary display work area (or over MainWindow's monitor)
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            int x = area.WorkArea.X + Math.Max(0, (area.WorkArea.Width - width) / 2);
            int y = area.WorkArea.Y + Math.Max(0, (area.WorkArea.Height - height) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
        catch
        {
        }
    }

    private void PopulateLocalizedText()
    {
        var loc = LocalizationService.Instance;
        HeadlineText.Text = loc.Format("UpdateWindowHeadlineFormat", _release.LatestVersion);
        SubtitleText.Text = loc.Format("UpdateWindowVersionSubtitleFormat", _release.CurrentVersion, _release.LatestVersion);
        Step1Text.Text = loc["UpdateStepDownload"];
        Step2Text.Text = loc["UpdateStepVerify"];
        Step3Text.Text = loc["UpdateStepInstall"];
        Step4Text.Text = loc["UpdateStepRelaunch"];
        StageText.Text = loc["UpdateConnectingDownload"];
        HintOrErrorText.Text = loc["UpdateWindowCancelConfirmHint"];
        RetryBtn.Content = loc["UpdateWindowRetryBtn"];
        CancelOrCloseBtn.Content = loc.Cancel;
    }

    private async Task RunDownloadAndHandoffAsync()
    {
        if (_isBusy) return;

        var loc = LocalizationService.Instance;
        _isBusy = true;
        _handoffStarted = false;
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();

        RetryBtn.Visibility = Visibility.Collapsed;
        CancelOrCloseBtn.IsEnabled = true;
        CancelOrCloseBtn.Content = loc.Cancel;
        HintOrErrorText.Foreground = GetThemeBrush("VaultSecondaryTextBrush");
        HintOrErrorText.Text = loc["UpdateWindowCancelConfirmHint"];
        SetActiveStep(1);
        SetOverallProgress(0, loc["UpdateConnectingDownload"], string.Empty, isIndeterminate: true);

        var progress = new Progress<UpdateDownloadProgress>(snap =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bool isVerifying = string.Equals(snap.StageText, loc["UpdateVerifyingSha256"], StringComparison.Ordinal) ||
                                   string.Equals(snap.StageText, loc["UpdateIntegrityVerified"], StringComparison.Ordinal);

                if (isVerifying)
                {
                    SetActiveStep(2);
                    double verifyPct = string.Equals(snap.StageText, loc["UpdateIntegrityVerified"], StringComparison.Ordinal) ? 60.0 : 54.0;
                    SetOverallProgress(verifyPct, snap.StageText, "SHA-256", isIndeterminate: false);
                    return;
                }

                // Map download 0-100% into overall 0-50% so installer handoff continues smoothly from 62% -> 100%
                double mappedPct = snap.TotalBytes > 0 ? snap.Percent * 0.50 : 0.0;
                string speedLabel = snap.SpeedBytesPerSec > 1024
                    ? $"{UnifiedFootageItem.FormatBytes((long)snap.SpeedBytesPerSec)}/s"
                    : (snap.TotalBytes > 0 ? $"{snap.Percent:0}%" : string.Empty);

                SetOverallProgress(mappedPct, snap.StageText, speedLabel, isIndeterminate: snap.TotalBytes <= 0);
            });
        });

        try
        {
            string installerPath = await Task.Run(
                () => _viewModel.UpdateService.DownloadAndVerifyInstallerAsync(_release, progress, _downloadCts.Token),
                _downloadCts.Token);

            _handoffStarted = true;
            CancelOrCloseBtn.IsEnabled = false;
            SetActiveStep(3);
            SetOverallProgress(62.0, loc["UpdateWindowLaunchingInstaller"], "62%", isIndeterminate: false);

            // Persist post-update receipt so the newly installed version shows the bottom-right changelog card
            _viewModel.UpdateService.SavePendingUpdateReceipt(_release);

            // Capture logical coordinates so the external WPF progress window opens at the same screen location
            double? winLeft = null;
            double? winTop = null;
            try
            {
                double dpiScale = GetDpiScale();
                winLeft = AppWindow.Position.X / dpiScale;
                winTop = AppWindow.Position.Y / dpiScale;
            }
            catch
            {
            }

            bool isDarkTheme = RootGrid.ActualTheme != ElementTheme.Light;
            string readySignalPath = _viewModel.UpdateService.LaunchVisibleUpdaterAndScheduleRestart(
                new VisibleUpdaterLaunchOptions(
                    InstallerExePath: installerPath,
                    CurrentProcessId: Environment.ProcessId,
                    CurrentVersion: _release.CurrentVersion,
                    TargetVersion: _release.LatestVersion,
                    IsDarkTheme: isDarkTheme,
                    WindowLeft: winLeft,
                    WindowTop: winTop));

            // Wait briefly for the external updater progress window to appear so the handoff is visually seamless
            for (int i = 0; i < 25; i++)
            {
                if (File.Exists(readySignalPath))
                {
                    break;
                }
                await Task.Delay(80);
            }

            // Cleanly stop active workers, release SingleInstanceGuard, and exit so Inno Setup overwrites files cleanly
            _viewModel.StopAllTransfersForExit();
            App.IsExplicitExitRequested = true;
            (Application.Current as App)?.CleanupServices();

            // Guarantee process termination so lingering WinUI/COM threads cannot keep SkyVault.exe locked during Inno Setup
            _ = Task.Delay(1200).ContinueWith(_ => Environment.Exit(0));

            Close();
            App.MainAppWindow?.Close();
            Application.Current.Exit();
        }
        catch (OperationCanceledException)
        {
            _isBusy = false;
            _handoffStarted = false;
            UpdateProgressBar.IsIndeterminate = false;
            StageText.Text = loc["UpdateWindowCancelled"];
            SpeedText.Text = string.Empty;
            HintOrErrorText.Text = string.Empty;
            RetryBtn.Visibility = Visibility.Visible;
            CancelOrCloseBtn.IsEnabled = true;
            CancelOrCloseBtn.Content = loc.Close;
        }
        catch (Exception ex)
        {
            _isBusy = false;
            _handoffStarted = false;
            UpdateProgressBar.IsIndeterminate = false;
            StageText.Text = loc["StatusFailed"];
            SpeedText.Text = string.Empty;
            HintOrErrorText.Foreground = GetThemeBrush("VaultDangerBrush");
            HintOrErrorText.Text = loc.Format("UpdateDlgFailedFormat", ex.Message);
            RetryBtn.Visibility = Visibility.Visible;
            CancelOrCloseBtn.IsEnabled = true;
            CancelOrCloseBtn.Content = loc.Close;
        }
    }

    private void SetOverallProgress(double percent, string stage, string speed, bool isIndeterminate)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);
        UpdateProgressBar.IsIndeterminate = isIndeterminate;
        if (!isIndeterminate)
        {
            UpdateProgressBar.Value = clamped;
            PercentBadgeText.Text = $"{(int)Math.Round(clamped)}%";
        }
        else
        {
            PercentBadgeText.Text = "...";
        }
        StageText.Text = stage;
        SpeedText.Text = speed;
    }

    private void SetActiveStep(int activeStep)
    {
        var accent = GetThemeBrush("VaultAccentBrush");
        var emerald = GetThemeBrush("VaultEmeraldBrush");
        var primary = GetThemeBrush("VaultPrimaryTextBrush");
        var secondary = GetThemeBrush("VaultSecondaryTextBrush");
        var muted = GetThemeBrush("VaultMutedTextBrush");

        ApplyStepVisual(Step1Icon, Step1Text, 1, activeStep, VaultSymbol.ArrowDownload, accent, emerald, primary, secondary, muted);
        ApplyStepVisual(Step2Icon, Step2Text, 2, activeStep, VaultSymbol.ShieldCheckmark, accent, emerald, primary, secondary, muted);
        ApplyStepVisual(Step3Icon, Step3Text, 3, activeStep, VaultSymbol.Settings, accent, emerald, primary, secondary, muted);
        ApplyStepVisual(Step4Icon, Step4Text, 4, activeStep, VaultSymbol.ArrowClockwise, accent, emerald, primary, secondary, muted);
    }

    private static void ApplyStepVisual(
        VaultIcon icon,
        Microsoft.UI.Xaml.Controls.TextBlock label,
        int stepNumber,
        int activeStep,
        VaultSymbol defaultSymbol,
        Brush accent,
        Brush emerald,
        Brush primary,
        Brush secondary,
        Brush muted)
    {
        if (stepNumber < activeStep)
        {
            icon.Symbol = VaultSymbol.CloudCheckmark;
            icon.Foreground = emerald;
            label.Foreground = secondary;
            label.FontWeight = FontWeights.Normal;
        }
        else if (stepNumber == activeStep)
        {
            icon.Symbol = defaultSymbol;
            icon.Foreground = accent;
            label.Foreground = primary;
            label.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            icon.Symbol = defaultSymbol;
            icon.Foreground = muted;
            label.Foreground = secondary;
            label.FontWeight = FontWeights.Normal;
        }
    }

    private Brush GetThemeBrush(string key)
    {
        string themeKey = RootGrid.ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        foreach (var dict in Application.Current.Resources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? tdObj) &&
                tdObj is ResourceDictionary themeDict &&
                themeDict.TryGetValue(key, out object? val) &&
                val is Brush themedBrush)
            {
                return themedBrush;
            }
        }

        if (Application.Current.Resources.TryGetValue(key, out object? appObj) && appObj is Brush appBrush)
        {
            return appBrush;
        }

        return new SolidColorBrush(RootGrid.ActualTheme == ElementTheme.Light ? Colors.Black : Colors.White);
    }

    private double GetDpiScale()
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero) return 1.0;
        uint dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void OnRetryClicked(object sender, RoutedEventArgs e)
    {
        _ = RunDownloadAndHandoffAsync();
    }

    private void OnCancelOrCloseClicked(object sender, RoutedEventArgs e)
    {
        if (_handoffStarted)
        {
            return;
        }

        if (_isBusy)
        {
            _downloadCts?.Cancel();
            return;
        }

        Close();
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_handoffStarted && !App.IsExplicitExitRequested)
        {
            args.Cancel = true;
            return;
        }

        if (_isBusy)
        {
            _downloadCts?.Cancel();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
