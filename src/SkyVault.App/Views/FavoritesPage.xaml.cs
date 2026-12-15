using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views.Dialogs;
using SkyVault.Core.Models;
using Windows.UI;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class FavoritesPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    private static readonly SolidColorBrush SelectedChipBgBrush = new(Color.FromArgb(46, 56, 189, 248));
    private static readonly SolidColorBrush SelectedChipBorderBrush = new(Color.FromArgb(170, 56, 189, 248));
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    private readonly DispatcherTimer _hoverFrameTimer;
    private readonly bool _isPageConstructed;
    private bool _suppressFilterEvents;
    private UnifiedFootageItem? _hoveredItem;
    private CancellationTokenSource? _hoverCts;
    private string[]? _activeHoverFrames;
    private int _hoverFrameIndex;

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

    private void RebuildTagFilterChips()
    {
        if (!_isPageConstructed || TagFilterChipsPanel is null) return;

        TagFilterChipsPanel.Children.Clear();
        if (ViewModel.CatalogTags.Count == 0) return;

        var primaryText = ResolveThemeBrush("VaultPrimaryTextBrush", SelectedChipBorderBrush);
        var secondaryText = ResolveThemeBrush("VaultSecondaryTextBrush", SelectedChipBorderBrush);
        var accentBrush = ResolveThemeBrush("VaultAccentBrush", SelectedChipBorderBrush);
        var defaultBg = ResolveThemeBrush("VaultHudSubCardBrush", TransparentBrush);
        var defaultBorder = ResolveThemeBrush("VaultCardBorderBrush", TransparentBrush);

        bool allTagsActive = string.IsNullOrWhiteSpace(ViewModel.SelectedTagFilter);
        TagFilterChipsPanel.Children.Add(CreateTagFilterButton(
            label: ViewModel.Loc.FavoritesAllTagsPill,
            countText: null,
            tagFilterValue: null,
            isActive: allTagsActive,
            showTagIcon: false,
            primaryText,
            secondaryText,
            accentBrush,
            defaultBg,
            defaultBorder));

        foreach (var tag in ViewModel.CatalogTags)
        {
            bool isActive = !allTagsActive &&
                            string.Equals(ViewModel.SelectedTagFilter, tag.Name, StringComparison.OrdinalIgnoreCase);

            TagFilterChipsPanel.Children.Add(CreateTagFilterButton(
                label: tag.Name,
                countText: tag.Count.ToString(),
                tagFilterValue: tag.Name,
                isActive: isActive,
                showTagIcon: true,
                primaryText,
                secondaryText,
                accentBrush,
                defaultBg,
                defaultBorder));
        }

        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(TagFilterChipsPanel);
        }
    }

    private Button CreateTagFilterButton(
        string label,
        string? countText,
        string? tagFilterValue,
        bool isActive,
        bool showTagIcon,
        Brush primaryText,
        Brush secondaryText,
        Brush accentBrush,
        Brush defaultBg,
        Brush defaultBorder)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (showTagIcon)
        {
            row.Children.Add(new VaultIcon
            {
                Symbol = VaultSymbol.Tag,
                FontSize = 10.5,
                Foreground = isActive ? accentBrush : secondaryText,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = isActive ? primaryText : secondaryText,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrEmpty(countText))
        {
            row.Children.Add(new TextBlock
            {
                Text = countText,
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = isActive ? accentBrush : secondaryText,
                Opacity = isActive ? 1.0 : 0.75,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var btn = new Button
        {
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 0,
            MinWidth = 0,
            CornerRadius = new CornerRadius(14),
            Background = isActive ? SelectedChipBgBrush : defaultBg,
            BorderBrush = isActive ? SelectedChipBorderBrush : defaultBorder,
            BorderThickness = new Thickness(1),
            Tag = tagFilterValue ?? string.Empty,
            Content = row
        };
        btn.Click += OnTagFilterChipClicked;
        return btn;
    }

    private void OnTagFilterChipClicked(object sender, RoutedEventArgs e)
    {
        if (!_isPageConstructed || sender is not Button { Tag: string rawTag }) return;
        StopActiveHoverPreview();

        if (string.IsNullOrWhiteSpace(rawTag))
        {
            ViewModel.SelectedTagFilter = null;
        }
        else if (string.Equals(ViewModel.SelectedTagFilter, rawTag, StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.SelectedTagFilter = null;
        }
        else
        {
            ViewModel.SelectedTagFilter = rawTag;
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

    private void OnFootageCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(border);
        }
    }

    private async void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionMotionHelper.AnimateCardScale(el, 1.022f);
        }

        if (sender is Border { Tag: UnifiedFootageItem item } && item.IsVideo)
        {
            await StartHoverPreviewAsync(item);
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionMotionHelper.AnimateCardScale(el, 1.0f);
        }

        if (sender is Border { Tag: UnifiedFootageItem item } && ReferenceEquals(_hoveredItem, item))
        {
            StopActiveHoverPreview();
        }
    }

    private async Task StartHoverPreviewAsync(UnifiedFootageItem item)
    {
        StopActiveHoverPreview();
        _hoveredItem = item;

        var cts = new CancellationTokenSource();
        _hoverCts = cts;
        var ct = cts.Token;

        try
        {
            await Task.Delay(180, ct);

            string[]? frames = ViewModel.HoverPreview.TryGetCachedFrames(item);
            if (frames is null)
            {
                var cloudAcc = ViewModel.Accounts.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
                               ?? ViewModel.Accounts.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                               ?? ViewModel.ActiveTargetAccount;

                frames = await Task.Run(
                    () => ViewModel.HoverPreview.GetOrGenerateHoverFramesAsync(item, ViewModel.CloudStreams, cloudAcc, ct),
                    ct);
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(_hoveredItem, item) || frames is not { Length: > 0 })
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(item.ThumbnailPath))
            {
                string bestPoster = frames.Length > 1 ? frames[1] : frames[0];
                item.ThumbnailPath = bestPoster;
                if (!string.IsNullOrWhiteSpace(item.CloudFileId))
                {
                    _ = Task.Run(() => ViewModel.Database.UpdateCloudFileThumbnailPathAsync(item.CloudFileId!, bestPoster));
                }
            }

            _activeHoverFrames = frames;
            _hoverFrameIndex = 0;
            ApplyCurrentHoverFrame();
            _hoverFrameTimer.Start();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void OnHoverFrameTimerTick(object? sender, object e)
    {
        if (_hoveredItem is null || _activeHoverFrames is not { Length: > 0 })
        {
            StopActiveHoverPreview();
            return;
        }

        _hoverFrameIndex = (_hoverFrameIndex + 1) % _activeHoverFrames.Length;
        ApplyCurrentHoverFrame();
    }

    private void ApplyCurrentHoverFrame()
    {
        if (_hoveredItem is null || _activeHoverFrames is not { Length: > 0 }) return;
        _hoveredItem.ActiveHoverFramePath = _activeHoverFrames[_hoverFrameIndex];
        _hoveredItem.HoverScrubPercent = ((_hoverFrameIndex + 1) * 100.0) / _activeHoverFrames.Length;
    }

    private void StopActiveHoverPreview()
    {
        _hoverFrameTimer?.Stop();

        var prevCts = Interlocked.Exchange(ref _hoverCts, null);
        prevCts?.Cancel();
        prevCts?.Dispose();

        if (_hoveredItem is not null)
        {
            _hoveredItem.ActiveHoverFramePath = null;
            _hoveredItem.HoverScrubPercent = 0;
            _hoveredItem = null;
        }
        _activeHoverFrames = null;
        _hoverFrameIndex = 0;
    }

    private void OnCardCheckBoxTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border border && border.Tag is UnifiedFootageItem item)
        {
            StopActiveHoverPreview();
            var playlist = ViewModel.GetVisibleFavoritesFlatItems();
            App.MainAppWindow?.OpenMediaViewer(item, border, customPlaylist: playlist);
        }
    }

    private void OnGroupSelectClicked(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is DateTimelineGroup grp)
        {
            ViewModel.ToggleGroupSelection(grp, cb.IsChecked == true);
        }
    }

    private void OnClearSelectionClicked(object sender, RoutedEventArgs e) => ViewModel.ClearSelection();

    private async void OnUploadSelectedClicked(object sender, RoutedEventArgs e) =>
        await ViewModel.EnqueueSelectedAsync(quickOffload: false);

    private async void OnOffloadSelectedClicked(object sender, RoutedEventArgs e) =>
        await ViewModel.EnqueueSelectedAsync(quickOffload: true);

    private async void OnCopySelectedClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? destFolder = NativeFileDialogs.PickFolder(hwnd, ViewModel.Loc.CopyToDialogTitle);
        if (string.IsNullOrWhiteSpace(destFolder)) return;

        await ViewModel.CopySelectedToFolderAsync(destFolder);
    }

    private async void OnFreeUpSpaceClicked(object sender, RoutedEventArgs e)
    {
        var plan = ViewModel.CreateFreeUpSpacePlan();
        var dialog = new FreeUpSpaceDialog(ViewModel, plan)
        {
            XamlRoot = XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    private Brush ResolveThemeBrush(string key, Brush fallback)
    {
        string themeKey = ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        if (TryFindThemeBrush(Application.Current.Resources, themeKey, key, out var themedBrush))
        {
            return themedBrush;
        }
        if (Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
        {
            return brush;
        }
        return fallback;
    }

    private static bool TryFindThemeBrush(ResourceDictionary dict, string themeKey, string brushKey, out Brush brush)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themeObj) &&
            themeObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(brushKey, out var val) &&
            val is Brush found)
        {
            brush = found;
            return true;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            if (TryFindThemeBrush(merged, themeKey, brushKey, out brush))
            {
                return true;
            }
        }

        brush = TransparentBrush;
        return false;
    }
}
