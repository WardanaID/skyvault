using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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

    // Lightweight single-card active hover frame cycler (0 idle CPU/RAM when not hovering a video card)
    private readonly DispatcherTimer _hoverFrameTimer;
    private readonly bool _isPageConstructed;
    private UnifiedFootageItem? _hoveredItem;
    private CancellationTokenSource? _hoverCts;
    private string[]? _activeHoverFrames;
    private int _hoverFrameIndex;

    public TimelinePage()
    {
        _hoverFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _hoverFrameTimer.Tick += OnHoverFrameTimerTick;

        InitializeComponent();
        _isPageConstructed = true;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private bool _suppressFilterEvents;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
            App.MainAppWindow.Activated += OnHostWindowActivated;
        }

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;
        CompositionMotionHelper.SyncFloatingImmediate(FloatingSelectionBar, ViewModel.HasSelection);

        RefreshMediaTypeComboLabels();
        PopulateAccountFilterDropdown();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
        }
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        StopActiveHoverPreview();
    }

    private void OnLocalizationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ViewModel.RunOnUi(() =>
        {
            RefreshMediaTypeComboLabels();
            PopulateAccountFilterDropdown();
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

    private void OnFootageCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && border.Tag is UnifiedFootageItem item)
        {
            _cardElementByUniqueKey[item.UniqueKey] = border;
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
            // 180ms debounce: fast mouse movements / scrolling trigger ZERO disk or network activity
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

            // If static poster thumbnail was still missing, permanently populate it from hover frame!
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
            App.MainAppWindow?.OpenMediaViewer(item, border);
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

    private async void OnSyncAllNewClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueAllPendingOnDriveAsync(ViewModel.PrimarySdCard?.DriveRoot, quickOffload: false);
    }

    private async void OnQuickOffloadAllClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueAllPendingOnDriveAsync(ViewModel.PrimarySdCard?.DriveRoot, quickOffload: true);
    }

    private async void OnUploadSelectedClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueSelectedAsync(quickOffload: false);
    }

    private async void OnOffloadSelectedClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueSelectedAsync(quickOffload: true);
    }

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
