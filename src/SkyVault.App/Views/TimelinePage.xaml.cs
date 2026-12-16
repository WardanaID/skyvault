using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views.Dialogs;
using SkyVault.Core.Models;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class TimelinePage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private readonly Dictionary<string, UIElement> _cardElementByUniqueKey = new(StringComparer.Ordinal);
    private readonly bool _isPageConstructed;
    private bool _suppressFilterEvents;

    public TimelinePage()
    {
        _hoverFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _hoverFrameTimer.Tick += OnHoverFrameTimerTick;

        _onScreenHudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1350) };
        _onScreenHudHideTimer.Tick += OnScreenHudHideTimerTick;

        InitializeComponent();
        _isPageConstructed = true;

        TimelineScrubber.ScrubStarted += OnScrubberScrubStarted;
        TimelineScrubber.ScrubRequested += OnScrubberScrubRequested;
        TimelineScrubber.ScrubCompleted += OnScrubberScrubCompleted;
        TimelineScrubber.WheelScrollRequested += OnScrubberWheelScrollRequested;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
            App.MainAppWindow.Activated += OnHostWindowActivated;
        }

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.TimelineGroups.CollectionChanged -= OnTimelineGroupsCollectionChanged;
        ViewModel.TimelineGroups.CollectionChanged += OnTimelineGroupsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;
        CompositionMotionHelper.SyncFloatingImmediate(FloatingSelectionBar, ViewModel.HasSelection);
        CompositionMotionHelper.SyncFloatingImmediate(OnScreenTimelineHud, false);

        TimelineScrubber.SetTooltipText(ViewModel.Loc.TimelineScrubberTooltip);
        RefreshMediaTypeComboLabels();
        PopulateAccountFilterDropdown();
        EnsureTimelineScrollViewerHooked();
        QueueTimelineScrubberRebuild();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
        }
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.TimelineGroups.CollectionChanged -= OnTimelineGroupsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        UnhookTimelineScrollViewer();
        DetachActiveHudGroup();
        _onScreenHudHideTimer.Stop();
        StopActiveHoverPreview();
    }

    private void OnLocalizationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ViewModel.RunOnUi(() =>
        {
            TimelineScrubber.SetTooltipText(ViewModel.Loc.TimelineScrubberTooltip);
            RefreshMediaTypeComboLabels();
            PopulateAccountFilterDropdown();
            QueueTimelineScrubberRebuild();
        });
    }

    private void RefreshMediaTypeComboLabels()
    {
        _suppressFilterEvents = true;
        try
        {
            int savedIdx = ViewModel.MediaFilter switch
            {
                MediaFilterMode.VideosOnly => 1,
                MediaFilterMode.PhotosAndRawOnly => 2,
                _ => 0
            };

            MediaAllItem.Content = ViewModel.Loc.MediaAll;
            MediaVideoItem.Content = ViewModel.Loc.MediaVideo;
            MediaPhotoItem.Content = ViewModel.Loc.MediaPhoto;

            MediaTypeCombo.SelectedIndex = -1;
            MediaTypeCombo.SelectedIndex = savedIdx;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasSelection))
        {
            ViewModel.RunOnUi(() =>
            {
                CompositionMotionHelper.SetFloatingVisibleAnimated(
                    FloatingSelectionBar,
                    ViewModel.HasSelection,
                    offsetX: 0f,
                    offsetY: 22f,
                    hiddenScale: 0.95f,
                    enterDurationMs: 225,
                    exitDurationMs: 160);
            });
        }
        else if (e.PropertyName is nameof(MainViewModel.CardWidth)
                 or nameof(MainViewModel.TimelineCardHeight)
                 or nameof(MainViewModel.UiScalePercent)
                 or nameof(MainViewModel.IsEmptyTimeline))
        {
            ViewModel.RunOnUi(QueueTimelineScrubberRebuild);
        }
    }

    private void OnHostWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            StopActiveHoverPreview();
        }
    }

    private void PopulateAccountFilterDropdown()
    {
        _suppressFilterEvents = true;
        try
        {
            string? currentAccId = ViewModel.AccountFilterId;
            AccountFilterCombo.Items.Clear();
            AccountFilterCombo.Items.Add(new ComboBoxItem { Content = ViewModel.Loc.AccountAll, Tag = "" });

            int selectedIdx = 0;
            for (int i = 0; i < ViewModel.Accounts.Count; i++)
            {
                var acc = ViewModel.Accounts[i];
                AccountFilterCombo.Items.Add(new ComboBoxItem { Content = acc.Email, Tag = acc.AccountId });
                if (!string.IsNullOrWhiteSpace(currentAccId) &&
                    string.Equals(acc.AccountId, currentAccId, StringComparison.Ordinal))
                {
                    selectedIdx = i + 1;
                }
            }
            AccountFilterCombo.SelectedIndex = selectedIdx;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void OnStatusFilterChecked(object sender, RoutedEventArgs e)
    {
        if (!_isPageConstructed || sender is not RadioButton rb || rb.Tag is not string tag) return;
        StopActiveHoverPreview();
        ViewModel.StatusFilter = tag switch
        {
            "PendingUpload" => TimelineFilterMode.PendingUpload,
            "SyncedCloud" => TimelineFilterMode.SyncedCloud,
            "OnSdCard" => TimelineFilterMode.OnSdCard,
            _ => TimelineFilterMode.All
        };
    }

    private void OnMediaTypeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isPageConstructed || _suppressFilterEvents || MediaTypeCombo is null) return;
        StopActiveHoverPreview();
        ViewModel.MediaFilter = MediaTypeCombo.SelectedIndex switch
        {
            1 => MediaFilterMode.VideosOnly,
            2 => MediaFilterMode.PhotosAndRawOnly,
            _ => MediaFilterMode.AllMedia
        };
    }

    private void OnAccountFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isPageConstructed || _suppressFilterEvents) return;
        if (AccountFilterCombo?.SelectedItem is ComboBoxItem cbi && cbi.Tag is string accountId)
        {
            StopActiveHoverPreview();
            ViewModel.AccountFilterId = string.IsNullOrWhiteSpace(accountId) ? null : accountId;
        }
    }

    private void OnFootageCardLoaded(object? sender, FootageCardEventArgs e)
    {
        _cardElementByUniqueKey[e.Item.UniqueKey] = e.CardElement;
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(e.CardElement);
        }
    }

    private void OnCardTapped(object? sender, FootageCardEventArgs e)
    {
        StopActiveHoverPreview();
        App.MainAppWindow?.OpenMediaViewer(e.Item, e.CardElement);
    }

    private void OnGroupSelectClicked(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is DateTimelineGroup grp)
        {
            ViewModel.ToggleGroupSelection(grp, cb.IsChecked == true);
        }
    }

    private void OnClearSelectionClicked(object? sender, RoutedEventArgs e) => ViewModel.ClearSelection();

    private async void OnSyncAllNewClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueAllPendingOnDriveAsync(ViewModel.PrimarySdCard?.DriveRoot, quickOffload: false);
    }

    private async void OnQuickOffloadAllClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueAllPendingOnDriveAsync(ViewModel.PrimarySdCard?.DriveRoot, quickOffload: true);
    }

    private async void OnUploadSelectedClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueSelectedAsync(quickOffload: false);
    }

    private async void OnOffloadSelectedClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueSelectedAsync(quickOffload: true);
    }

    private async void OnCopySelectedClicked(object? sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? destFolder = NativeFileDialogs.PickFolder(hwnd, ViewModel.Loc.CopyToDialogTitle);
        if (string.IsNullOrWhiteSpace(destFolder)) return;

        await ViewModel.CopySelectedToFolderAsync(destFolder);
    }

    private async void OnFreeUpSpaceClicked(object? sender, RoutedEventArgs e)
    {
        var plan = ViewModel.CreateFreeUpSpacePlan();
        var dialog = new FreeUpSpaceDialog(ViewModel, plan)
        {
            XamlRoot = XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    private void OnGoToAccountsClicked(object sender, RoutedEventArgs e) => App.MainAppWindow?.NavigateByTag("accounts");

    private async void OnQuickAddLocalFolderClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? folder = NativeFileDialogs.PickFolder(hwnd, ViewModel.Loc["PickLocalFootageFolderTitle"]);
        if (string.IsNullOrWhiteSpace(folder)) return;

        await Task.Run(() => ViewModel.Database.AddWatchedFolderAsync(folder));
        _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
    }
}
