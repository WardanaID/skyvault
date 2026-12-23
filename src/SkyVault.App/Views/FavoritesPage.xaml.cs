using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views.Dialogs;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class FavoritesPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    private readonly bool _isPageConstructed;
    private bool _suppressFilterEvents;
    private TimelineRowProjection _favoritesRowProjection = TimelineRowProjection.Empty;
    private bool _favoritesRowsDirty = true;
    private bool _favoritesRowRebuildQueued;
    private bool _favoritesForceRowRebuild;

    public FavoritesPage()
    {
        _hoverFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _hoverFrameTimer.Tick += OnHoverFrameTimerTick;

        InitializeComponent();
        _isPageConstructed = true;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        ActualThemeChanged += (_, _) => RebuildTagFilterChips();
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
        ViewModel.FavoritesGroups.CollectionChanged -= OnFavoritesGroupsCollectionChanged;
        ViewModel.FavoritesGroups.CollectionChanged += OnFavoritesGroupsCollectionChanged;
        ViewModel.CatalogTags.CollectionChanged -= OnCatalogTagsCollectionChanged;
        ViewModel.CatalogTags.CollectionChanged += OnCatalogTagsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;

        CompositionMotionHelper.SyncFloatingImmediate(FloatingSelectionBar, ViewModel.HasSelection);
        SyncFilterControlsFromViewModel();
        RefreshMediaTypeComboLabels();
        RebuildTagFilterChips();
        QueueFavoritesRowRebuild(forceRowRebuild: true);
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
        }
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.FavoritesGroups.CollectionChanged -= OnFavoritesGroupsCollectionChanged;
        ViewModel.CatalogTags.CollectionChanged -= OnCatalogTagsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        StopActiveHoverPreview();
    }

    private void OnFavoritesListViewLoaded(object sender, RoutedEventArgs e)
    {
        QueueFavoritesRowRebuild(forceRowRebuild: true);
    }

    private void OnFavoritesListViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RebuildFavoritesRowsIfNeeded(forceRowRebuild: false);
    }

    private void OnFavoritesGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _favoritesRowsDirty = true;
        QueueFavoritesRowRebuild(forceRowRebuild: true);
    }

    private void QueueFavoritesRowRebuild(bool forceRowRebuild = false)
    {
        if (forceRowRebuild) _favoritesForceRowRebuild = true;
        if (_favoritesRowRebuildQueued) return;

        _favoritesRowRebuildQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _favoritesRowRebuildQueued = false;
            bool force = _favoritesForceRowRebuild;
            _favoritesForceRowRebuild = false;
            RebuildFavoritesRowsIfNeeded(force);
        });
    }

    private void RebuildFavoritesRowsIfNeeded(bool forceRowRebuild)
    {
        if (ViewModel.IsEmptyFavoritesView || ViewModel.FavoritesGroups.Count == 0)
        {
            _favoritesRowProjection = TimelineRowProjection.Empty;
            _favoritesRowsDirty = false;
            FavoritesListView.ItemsSource = null;
            return;
        }

        double pad = FavoritesListView.Padding.Left + FavoritesListView.Padding.Right;
        double contentWidth = Math.Max(180.0, FavoritesListView.ActualWidth - pad);
        int desiredCols = TimelineScrubberCalculator.ComputeColumnCount(contentWidth, ViewModel.CardWidth);
        double desiredCardH = Math.Max(120.0, Math.Round(ViewModel.TimelineCardHeight));

        bool needsRebuild = forceRowRebuild ||
                            _favoritesRowsDirty ||
                            !_favoritesRowProjection.HasRows ||
                            _favoritesRowProjection.Columns != desiredCols ||
                            Math.Abs(_favoritesRowProjection.CardHeight - desiredCardH) > 0.5;

        if (!needsRebuild) return;

        _favoritesRowProjection = TimelineRowBuilder.Build(ViewModel.FavoritesGroups, desiredCols, desiredCardH);
        _favoritesRowsDirty = false;
        FavoritesListView.ItemsSource = _favoritesRowProjection.Rows;
    }

    private void OnHostWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            StopActiveHoverPreview();
        }
    }

    private void OnLocalizationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ViewModel.RunOnUi(() =>
        {
            RefreshMediaTypeComboLabels();
            RebuildTagFilterChips();
        });
    }

    private void OnCatalogTagsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ViewModel.RunOnUi(RebuildTagFilterChips);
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
        else if (e.PropertyName == nameof(MainViewModel.SelectedTagFilter))
        {
            ViewModel.RunOnUi(RebuildTagFilterChips);
        }
        else if (e.PropertyName is nameof(MainViewModel.FavoritesFilter) or nameof(MainViewModel.FavoritesMediaFilter))
        {
            ViewModel.RunOnUi(() =>
            {
                SyncFilterControlsFromViewModel();
                RefreshMediaTypeComboLabels();
            });
        }
        else if (e.PropertyName is nameof(MainViewModel.CardWidth)
                 or nameof(MainViewModel.TimelineCardHeight)
                 or nameof(MainViewModel.IsEmptyFavoritesView))
        {
            ViewModel.RunOnUi(() => QueueFavoritesRowRebuild(forceRowRebuild: false));
        }
    }

    private void SyncFilterControlsFromViewModel()
    {
        _suppressFilterEvents = true;
        try
        {
            FilterAllLabeledBtn.IsChecked = ViewModel.FavoritesFilter == FavoritesFilterMode.AllLabeled;
            FilterFavoritesOnlyBtn.IsChecked = ViewModel.FavoritesFilter == FavoritesFilterMode.FavoritesOnly;
            FilterTaggedOnlyBtn.IsChecked = ViewModel.FavoritesFilter == FavoritesFilterMode.TaggedOnly;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void RefreshMediaTypeComboLabels()
    {
        _suppressFilterEvents = true;
        try
        {
            int savedIdx = ViewModel.FavoritesMediaFilter switch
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

    private void OnFavoritesModeChecked(object sender, RoutedEventArgs e)
    {
        if (!_isPageConstructed || _suppressFilterEvents || sender is not RadioButton rb || rb.Tag is not string tag) return;
        StopActiveHoverPreview();
        ViewModel.FavoritesFilter = tag switch
        {
            "FavoritesOnly" => FavoritesFilterMode.FavoritesOnly,
            "TaggedOnly" => FavoritesFilterMode.TaggedOnly,
            _ => FavoritesFilterMode.AllLabeled
        };
    }

    private void OnMediaTypeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isPageConstructed || _suppressFilterEvents || MediaTypeCombo is null) return;
        StopActiveHoverPreview();
        ViewModel.FavoritesMediaFilter = MediaTypeCombo.SelectedIndex switch
        {
            1 => MediaFilterMode.VideosOnly,
            2 => MediaFilterMode.PhotosAndRawOnly,
            _ => MediaFilterMode.AllMedia
        };
    }

    private void OnOpenTimelineClicked(object sender, RoutedEventArgs e) => App.MainAppWindow?.NavigateByTag("timeline");

    private void OnResetFiltersClicked(object sender, RoutedEventArgs e)
    {
        StopActiveHoverPreview();
        ViewModel.ResetFavoritesFilters();
        SyncFilterControlsFromViewModel();
        RefreshMediaTypeComboLabels();
        RebuildTagFilterChips();
    }

    private void OnFootageCardLoaded(object? sender, FootageCardEventArgs e)
    {
        // Text scaling and viewport thumbnail prioritization are handled directly inside FootageCardControl.
    }

    private void OnCardTapped(object? sender, FootageCardEventArgs e)
    {
        StopActiveHoverPreview();
        var playlist = ViewModel.GetVisibleFavoritesFlatItems();
        App.MainAppWindow?.OpenMediaViewer(e.Item, e.CardElement, customPlaylist: playlist);
    }

    private void OnGroupSelectClicked(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is DateTimelineGroup grp)
        {
            ViewModel.ToggleGroupSelection(grp, cb.IsChecked == true);
        }
    }

    private void OnClearSelectionClicked(object? sender, RoutedEventArgs e) => ViewModel.ClearSelection();

    private async void OnUploadSelectedClicked(object? sender, RoutedEventArgs e) =>
        await ViewModel.EnqueueSelectedAsync(quickOffload: false);

    private async void OnOffloadSelectedClicked(object? sender, RoutedEventArgs e) =>
        await ViewModel.EnqueueSelectedAsync(quickOffload: true);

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
}
