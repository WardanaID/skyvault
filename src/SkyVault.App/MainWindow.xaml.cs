using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views;
using SkyVault.Core.Services;
using Windows.Graphics;

namespace SkyVault.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    private bool _syncingNavSelection;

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
}
