using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace SkyVault.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    private DispatcherTimer? _toastTimer;
    private bool _syncingNavSelection;
    private bool _closeWarningDialogOpen;

    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        TryApplyMicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var tb = AppWindow.TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        AppWindow.Resize(new SizeInt32(1420, 880));
        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SkyVault.ico");
        if (File.Exists(icoPath))
        {
            try { AppWindow.SetIcon(icoPath); } catch { }
        }
        AppWindow.Closing += OnAppWindowClosing;

        ViewModel.ToastMessageRaised += (_, msg) => ShowToast(msg);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;
        MediaOverlay.CloseRequested += OnMediaOverlayCloseRequested;
        RootGrid.Loaded += OnRootGridLoaded;
        RootGrid.PreviewKeyDown += OnRootGridPreviewKeyDown;
        SizeChanged += OnWindowSizeChanged;

        ContentFrame.Navigate(typeof(TimelinePage), null, new SuppressNavigationTransitionInfo());
    }

    private void OnRootGridLoaded(object sender, RoutedEventArgs e)
    {
        ApplyDisplayScaling(ViewModel.UiScalePercent, ViewModel.TextScalePercent);
    }

    private void OnWindowSizeChanged(object sender, Microsoft.UI.Xaml.WindowSizeChangedEventArgs args)
    {
        UpdateTitleBarMetricsForScale();
    }

    private void OnLocalizationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!UiScalingService.Instance.ShouldApplyTextScale)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(RootGrid);
        });
    }

    private async void OnRootGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        var altState = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu);
        bool isCtrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        bool isAltDown = (altState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        if (!isCtrlDown || isAltDown)
        {
            return;
        }

        const Windows.System.VirtualKey oemPlus = (Windows.System.VirtualKey)187;
        const Windows.System.VirtualKey oemMinus = (Windows.System.VirtualKey)189;

        if (e.Key is Windows.System.VirtualKey.Add or oemPlus)
        {
            e.Handled = true;
            await ViewModel.StepUiScaleAsync(+1, showToast: true);
        }
        else if (e.Key is Windows.System.VirtualKey.Subtract or oemMinus)
        {
            e.Handled = true;
            await ViewModel.StepUiScaleAsync(-1, showToast: true);
        }
        else if (e.Key is Windows.System.VirtualKey.Number0 or Windows.System.VirtualKey.NumberPad0)
        {
            e.Handled = true;
            await ViewModel.SetUiScalePercentAsync(UiScalingPolicy.DefaultUiScalePercent, showToast: true);
        }
    }

    public void ApplyDisplayScaling(int uiScalePercent, int textScalePercent)
    {
        UiScalingService.Instance.UpdateScale(uiScalePercent, textScalePercent);
        UiScaleHost.ScaleFactor = UiScalingService.Instance.UiScaleFactor;
        UpdateTitleBarMetricsForScale();

        UiScalingService.Instance.ApplyTextScaleToSubtree(RootGrid);

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            UpdateTitleBarMetricsForScale();
            try
            {
                SetTitleBar(TitleBarDragRegion);
            }
            catch
            {
            }

            if (UiScalingService.Instance.ShouldApplyTextScale)
            {
                UiScalingService.Instance.ApplyTextScaleToSubtree(RootGrid);
            }
        });
    }

    private void UpdateTitleBarMetricsForScale()
    {
        double rightInsetDips = 0.0;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported() && RootGrid.XamlRoot is { RasterizationScale: > 0 } xamlRoot)
            {
                rightInsetDips = AppWindow.TitleBar.RightInset / xamlRoot.RasterizationScale;
            }
        }
        catch
        {
        }

        double logicalRightPad = UiScalingPolicy.ComputeTitleBarRightPadding(
            rightInsetDips,
            UiScalingService.Instance.UiScalePercent);
        AppTitleBar.Padding = new Thickness(16, 0, logicalRightPad, 0);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsPostUpdateChangelogVisible) or nameof(MainViewModel.PostUpdateChangelogVisibility))
        {
            ViewModel.RunOnUi(() =>
            {
                CompositionMotionHelper.SetFloatingVisibleAnimated(
                    PostUpdateChangelogCard,
                    ViewModel.IsPostUpdateChangelogVisible,
                    offsetX: 16f,
                    offsetY: 18f,
                    hiddenScale: 0.96f,
                    enterDurationMs: 240,
                    exitDurationMs: 165);
                if (ViewModel.IsPostUpdateChangelogVisible && UiScalingService.Instance.ShouldApplyTextScale)
                {
                    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                        UiScalingService.Instance.ApplyTextScaleToSubtree(PostUpdateChangelogCard));
                }
            });
        }
        else if (e.PropertyName is nameof(MainViewModel.IsCopyWidgetVisible) or nameof(MainViewModel.CopyWidgetVisibility))
        {
            ViewModel.RunOnUi(() =>
            {
                CompositionMotionHelper.SetFloatingVisibleAnimated(
                    CopyProgressCard,
                    ViewModel.IsCopyWidgetVisible,
                    offsetX: 16f,
                    offsetY: 18f,
                    hiddenScale: 0.96f,
                    enterDurationMs: 240,
                    exitDurationMs: 165);
                if (ViewModel.IsCopyWidgetVisible && UiScalingService.Instance.ShouldApplyTextScale)
                {
                    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                        UiScalingService.Instance.ApplyTextScaleToSubtree(CopyProgressCard));
                }
            });
        }
        else if (e.PropertyName is nameof(MainViewModel.IsUploadWidgetVisible)
                 or nameof(MainViewModel.IsUploadWidgetMinimized)
                 or nameof(MainViewModel.ExpandedUploadCardVisibility)
                 or nameof(MainViewModel.MinimizedUploadPillVisibility))
        {
            ViewModel.RunOnUi(() =>
            {
                UpdateUploadFloatingWidgetsAnimated();
                if (ViewModel.IsUploadWidgetVisible && UiScalingService.Instance.ShouldApplyTextScale)
                {
                    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                        UiScalingService.Instance.ApplyTextScaleToSubtree(BottomRightHudStack));
                }
            });
        }
    }

    private void UpdateUploadFloatingWidgetsAnimated()
    {
        bool showExpanded = ViewModel.IsUploadWidgetVisible && !ViewModel.IsUploadWidgetMinimized;
        bool showMinimized = ViewModel.IsUploadWidgetVisible && ViewModel.IsUploadWidgetMinimized;

        CompositionMotionHelper.SetFloatingVisibleAnimated(
            ExpandedUploadCard,
            showExpanded,
            offsetX: 16f,
            offsetY: 18f,
            hiddenScale: 0.96f,
            enterDurationMs: 240,
            exitDurationMs: 165);

        CompositionMotionHelper.SetFloatingVisibleAnimated(
            MinimizedUploadPill,
            showMinimized,
            offsetX: 10f,
            offsetY: 14f,
            hiddenScale: 0.94f,
            enterDurationMs: 215,
            exitDurationMs: 150);
    }

    private void TryApplyMicaBackdrop()
    {
        if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        }
        else if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
    }

    public void ApplyThemeSetting(string themeMode)
    {
        var theme = themeMode switch
        {
            "Light" => ElementTheme.Light,
            "System" => ElementTheme.Default,
            _ => ElementTheme.Dark
        };
        UiScaleHost.RequestedTheme = theme;
        RootGrid.RequestedTheme = theme;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavSelection) return;
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateInternal(tag);
        }
    }

    private void OnRootNavLoaded(object sender, RoutedEventArgs e) => SyncPaneFooterLayout(RootNav.IsPaneOpen);
    private void OnRootNavPaneOpening(NavigationView sender, object args) => SyncPaneFooterLayout(true);
    private void OnRootNavPaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) => SyncPaneFooterLayout(false);
    private void OnRootNavDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args) => SyncPaneFooterLayout(sender.IsPaneOpen);

    private void SyncPaneFooterLayout(bool isPaneOpen)
    {
        ExpandedPaneFooterCard.Visibility = isPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        CollapsedPaneFooterButton.Visibility = isPaneOpen ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSpeedPillClicked(object sender, RoutedEventArgs e) => NavigateByTag("transfers");
    private void OnAccountPillClicked(object sender, RoutedEventArgs e) => NavigateByTag("accounts");
    private async void OnOpenDiagnosticsLogClicked(object sender, RoutedEventArgs e) => await ShowDiagnosticsLogDialogAsync();

    public async Task ShowDiagnosticsLogDialogAsync(string? filterFileName = null)
    {
        if (RootGrid.XamlRoot is null) return;
        var dlg = new Views.Dialogs.DiagnosticsLogDialog(filterFileName)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dlg);
        await dlg.ShowAsync();
    }

    public void NavigateByTag(string tag)
    {
        _syncingNavSelection = true;
        try
        {
            RootNav.SelectedItem = tag switch
            {
                "timeline" => NavTimelineItem,
                "favorites" => NavFavoritesItem,
                "flightmap" => NavFlightMapItem,
                "sources" => NavSourcesItem,
                "transfers" => NavTransfersItem,
                "explorer" => NavDriveExplorerItem,
                "accounts" => NavAccountsItem,
                "settings" => NavSettingsItem,
                _ => NavTimelineItem
            };
        }
        finally
        {
            _syncingNavSelection = false;
        }

        NavigateInternal(tag);
    }

    private void NavigateInternal(string tag)
    {
        Type targetType = tag switch
        {
            "timeline" => typeof(TimelinePage),
            "favorites" => typeof(FavoritesPage),
            "flightmap" => typeof(FlightMapPage),
            "sources" => typeof(SourcesPage),
            "transfers" => typeof(TransfersPage),
            "explorer" => typeof(DriveExplorerPage),
            "accounts" => typeof(AccountsPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(TimelinePage)
        };

        if (ContentFrame.CurrentSourcePageType == targetType) return;

        if (MediaOverlay.Visibility == Visibility.Visible)
        {
            MediaOverlay.Visibility = Visibility.Collapsed;
        }

        ContentFrame.Navigate(targetType, null, new EntranceNavigationTransitionInfo());
    }

    public async void OpenMediaViewer(
        UnifiedFootageItem item,
        UIElement? sourceThumbnailElement,
        IReadOnlyList<UnifiedFootageItem>? customPlaylist = null)
    {
        await MediaOverlay.OpenItemAsync(item, ViewModel, customPlaylist);
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(MediaOverlay);
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                UiScalingService.Instance.ApplyTextScaleToSubtree(MediaOverlay));
        }
    }

    private async void OnUpdatePillClicked(object sender, RoutedEventArgs e)
    {
        if (ViewModel.LatestUpdateInfo is { } info)
        {
            await ShowAppUpdateDialogAsync(info);
        }
    }

    public async Task ShowAppUpdateDialogAsync(SkyVault.Core.Services.AppUpdateCheckResult releaseInfo)
    {
        if (RootGrid.XamlRoot is null) return;
        var dlg = new Views.Dialogs.AppUpdateDialog(ViewModel, releaseInfo)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dlg);
        await dlg.ShowAsync();
    }

    private async void OnOpenFullChangelogFromCardClicked(object sender, RoutedEventArgs e)
    {
        await ShowChangelogDialogAsync();
    }

    public async Task ShowChangelogDialogAsync()
    {
        if (RootGrid.XamlRoot is null) return;
        var dlg = new Views.Dialogs.ChangelogDialog(ViewModel)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dlg);
        await dlg.ShowAsync();
    }

    private void OnMediaOverlayCloseRequested(object? sender, UnifiedFootageItem closedItem)
    {
        MediaOverlay.Visibility = Visibility.Collapsed;
    }

    public void ShowToast(string message)
    {
        AppToastMessageText.Text = message;
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            AppToastCard,
            shouldShow: true,
            offsetX: 0f,
            offsetY: 18f,
            hiddenScale: 0.96f,
            enterDurationMs: 220,
            exitDurationMs: 160);
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(AppToastCard);
        }

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.8) };
        _toastTimer.Tick += (_, _) => DismissToast();
        _toastTimer.Start();
    }

    private void OnDismissToastClicked(object sender, RoutedEventArgs e) => DismissToast();

    private void DismissToast()
    {
        _toastTimer?.Stop();
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            AppToastCard,
            shouldShow: false,
            offsetX: 0f,
            offsetY: 16f,
            hiddenScale: 0.96f,
            enterDurationMs: 220,
            exitDurationMs: 160);
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsExplicitExitRequested)
        {
            (Application.Current as App)?.CleanupServices();
            return;
        }

        // Prevent accidental close while uploads are actively running!
        if (ViewModel.HasActiveTransfers)
        {
            args.Cancel = true;
            if (_closeWarningDialogOpen || RootGrid.XamlRoot is null) return;

            _closeWarningDialogOpen = true;
            try
            {
                int remaining = ViewModel.RunningAndQueuedJobs.Count;
                var warnDialog = new Views.Dialogs.CloseTransferWarningDialog(
                    remaining,
                    ViewModel.OverallQueueSummary,
                    ViewModel.CopyWidgetHeaderText)
                {
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };
                UiScalingService.Instance.ApplyToDialog(warnDialog);

                await warnDialog.ShowAsync();
                if (warnDialog.SelectedAction == Views.Dialogs.CloseTransferWarningAction.HideToTray)
                {
                    sender.Hide();
                    ViewModel.TrayService.ShowNotification(
                        ViewModel.Loc["TrayRunningTitle"],
                        ViewModel.Loc["TrayRunningBody"]);
                }
                else if (warnDialog.SelectedAction == Views.Dialogs.CloseTransferWarningAction.StopAndExit)
                {
                    ViewModel.StopAllTransfersForExit();
                    App.IsExplicitExitRequested = true;
                    (Application.Current as App)?.CleanupServices();
                    Close();
                    Application.Current.Exit();
                }
            }
            finally
            {
                _closeWarningDialogOpen = false;
            }
            return;
        }

        (Application.Current as App)?.CleanupServices();
    }

    public void RestoreFromTray()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
            }
            SetForegroundWindow(hwnd);
        }

        Activate();
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
