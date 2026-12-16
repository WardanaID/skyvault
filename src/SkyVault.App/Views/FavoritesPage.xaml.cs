using System.Collections.Specialized;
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

public sealed partial class FavoritesPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    private readonly bool _isPageConstructed;
    private bool _suppressFilterEvents;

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
        ViewModel.CatalogTags.CollectionChanged -= OnCatalogTagsCollectionChanged;
        ViewModel.CatalogTags.CollectionChanged += OnCatalogTagsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;

        CompositionMotionHelper.SyncFloatingImmediate(FloatingSelectionBar, ViewModel.HasSelection);
        SyncFilterControlsFromViewModel();
        RefreshMediaTypeComboLabels();
        RebuildTagFilterChips();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
        }
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.CatalogTags.CollectionChanged -= OnCatalogTagsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        StopActiveHoverPreview();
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
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(e.CardElement);
        }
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
