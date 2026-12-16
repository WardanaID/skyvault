using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using Windows.Media.Core;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay : UserControl
{
    private UnifiedFootageItem? _currentItem;
    private List<UnifiedFootageItem> _playlist = [];
    private int _currentIndex = -1;

    private readonly bool _isComponentInitialized;
    private MainViewModel? _viewModel;
    private List<TelemetryFrame> _srtFrames = [];
    private DroneTrajectorySummary _currentTrajectory = DroneTrajectorySummary.Empty;
    private readonly DispatcherTimer _hudSyncTimer;

    private CancellationTokenSource? _loadCts;
    private GoogleDriveSeekableStream? _activeCloudStream;
    private CloudVirtualKeyframeStream? _activeKeyframeStream;
    private FileStream? _activeLocalProxyStream;
    private MediaSource? _activeMediaSource;
    private TimeSpan _pendingResumePosition = TimeSpan.Zero;
    private bool _keepNoticeBrieflyOnOpen;
    private bool _suppressComboEvent;
    private bool _isClosing;
    private bool _triedFallbackForCurrent;

    private readonly DispatcherTimer _statusMorphTimer;
    private Storyboard? _statusMorphStoryboard;
    private bool _isTopTagFlyoutOpen;
    private bool _suppressTagSuggestTextChanged;

    public event EventHandler<UnifiedFootageItem>? CloseRequested;

    public MediaViewerOverlay()
    {
        InitializeComponent();
        _isComponentInitialized = true;

        var slideDuration = TimeSpan.FromMilliseconds(220);
        TelemetryHudPanel.TranslationTransition = new Vector3Transition { Duration = slideDuration };
        TelemetryMiniMap.TranslationTransition = new Vector3Transition { Duration = slideDuration };
        PrevMediaBtn.TranslationTransition = new Vector3Transition { Duration = slideDuration };

        _hudSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _hudSyncTimer.Tick += OnHudSyncTick;

        _statusMorphTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1850) };
        _statusMorphTimer.Tick += OnStatusMorphTimerTick;

        TelemetryMiniMap.ExpandedStateChanged += OnTelemetryMiniMapExpandedChanged;
        ActualThemeChanged += (_, _) => RefreshCurrentItemLabelUi();
        Unloaded += OnOverlayUnloaded;
    }

    public async Task OpenItemAsync(
        UnifiedFootageItem item,
        MainViewModel viewModel,
        IReadOnlyList<UnifiedFootageItem>? customPlaylist = null)
    {
        _isClosing = false;
        if (_viewModel is not null)
        {
            _viewModel.LabelsUpdated -= OnViewModelLabelsUpdated;
        }
        _viewModel = viewModel;
        _viewModel.LabelsUpdated += OnViewModelLabelsUpdated;
        _playlist = customPlaylist is { Count: > 0 }
            ? customPlaylist.ToList()
            : viewModel.GetVisibleFlatItems();
        _currentIndex = _playlist.FindIndex(x => x.UniqueKey == item.UniqueKey);
        if (_currentIndex < 0)
        {
            _playlist = [item];
            _currentIndex = 0;
        }

        TelemetryMiniMap.CollapseImmediate();
        CompositionMotionHelper.ResetMediaSlideTransition(ActiveMediaContentGrid, OutgoingTransitionImage);
        PrepareImmediatePreviewPoster(item);
        Visibility = Visibility.Visible;
        Focus(FocusState.Programmatic);

        CompositionMotionHelper.AnimateOverlayOpen(OverlayRootGrid, MediaStageContainer);

        await BindItemAndStartMediaAsync(item, delayVideoDecodeMs: 135);
    }

    private void PrepareImmediatePreviewPoster(UnifiedFootageItem item)
    {
        StopMediaPlayback();
        VideoPlayer.Visibility = Visibility.Collapsed;
        StillPreviewImage.Visibility = Visibility.Visible;
        CloudOnlyNotice.Visibility = Visibility.Collapsed;
        UpdateTelemetryVerticalOffset(forceImmediate: true);

        string? posterPath = !item.IsVideo && !string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath)
            ? item.LocalFilePath
            : item.ThumbnailPath;

        StillPreviewImage.Source = !string.IsNullOrWhiteSpace(posterPath) && File.Exists(posterPath)
            ? new BitmapImage(new Uri(posterPath, UriKind.Absolute))
            : null;
    }

    private async Task BindItemAndStartMediaAsync(UnifiedFootageItem item, int delayVideoDecodeMs)
    {
        var prevCts = Interlocked.Exchange(ref _loadCts, new CancellationTokenSource());
        prevCts?.Cancel();
        prevCts?.Dispose();
        var ct = _loadCts!.Token;

        _currentItem = item;
        _triedFallbackForCurrent = false;
        _pendingResumePosition = TimeSpan.Zero;

        TitleFileNameText.Text = item.FileName;
        ToolTipService.SetToolTip(TitleFileNameText, item.FileName);
        PositionCounterText.Text = $"{_currentIndex + 1} / {_playlist.Count}";
        PrevMediaBtn.IsEnabled = _currentIndex > 0;
        PrevMediaBtn.Opacity = _currentIndex > 0 ? 1.0 : 0.3;
        NextMediaBtn.IsEnabled = _currentIndex < _playlist.Count - 1;
        NextMediaBtn.Opacity = _currentIndex < _playlist.Count - 1 ? 1.0 : 0.3;

        var loc = LocalizationService.Instance;
        ApplyStatusPillAndStartMorph(item, loc);
        RefreshCurrentItemLabelUi();

        _suppressTagSuggestTextChanged = true;
        DrawerTagSuggestBox.Text = string.Empty;
        TopTagSuggestBox.Text = string.Empty;
        _suppressTagSuggestTextChanged = false;
        DrawerTagSuggestBox.IsSuggestionListOpen = false;
        TopTagSuggestBox.IsSuggestionListOpen = false;
        if (_isTopTagFlyoutOpen)
        {
            TopTagFlyout.Hide();
        }

        OpenDriveWebBtn.Visibility = !string.IsNullOrWhiteSpace(item.CloudWebViewLink) ? Visibility.Visible : Visibility.Collapsed;

        string capturedStr = item.CaptureTimeLocal.ToString("dd MMM yyyy HH:mm:ss", loc.CurrentCulture);
        DetailSpecsText.Text = $"{item.ResolutionBadge}  |  {item.FormattedSize}\n{loc["ViewerCapturedPrefix"]}: {capturedStr}" +
            (item.HasLocation ? $"\n{loc["ViewerLocationPrefix"]}: {item.LocationName}" : string.Empty);
        DetailLocalPathText.Text = !string.IsNullOrWhiteSpace(item.LocalFilePath)
            ? $"{item.LocalFilePath}{(item.HasSrt ? " (+ .SRT)" : "")}{(item.HasProxy ? " (+ Proxy)" : "")}"
            : loc["ViewerNotOnSdStreamCloud"];
        DetailCloudPathText.Text = !string.IsNullOrWhiteSpace(item.CloudAccountEmail)
            ? $"{item.CloudAccountEmail}\n/{item.CloudFolderPath}/{item.FileName}"
            : loc["ViewerNotUploadedYet"];
        DetailLocalMd5Text.Text = $"{loc["ViewerLocalMd5Label"],-5} : {(string.IsNullOrWhiteSpace(item.Md5Checksum) ? loc["ViewerComputedOnSync"] : item.Md5Checksum)}";
        DetailCloudMd5Text.Text = $"Cloud : {(string.IsNullOrWhiteSpace(item.CloudMd5Checksum) ? "--" : item.CloudMd5Checksum)}";

        bool hasProxyOnDisk = !string.IsNullOrWhiteSpace(item.LocalProxyPath) && File.Exists(item.LocalProxyPath);
        string? originalVideoPath = GetOriginalVideoPath(item);
        bool isCloudStreamVideo = item.IsVideo &&
                                  string.IsNullOrWhiteSpace(originalVideoPath) &&
                                  !hasProxyOnDisk &&
                                  !string.IsNullOrWhiteSpace(item.CloudFileId);

        ConfigureQualitySelectorUi(item, hasProxyOnDisk, originalVideoPath, isCloudStreamVideo);

        _srtFrames = [];
        _currentTrajectory = DroneTrajectorySummary.Empty;
        TelemetryMiniMap.ClearTrajectory();
        UpdateHudVisibility();

        _ = LoadSrtTelemetryInBackgroundAsync(item, ct);

        if (delayVideoDecodeMs > 0)
        {
            try { await Task.Delay(delayVideoDecodeMs, ct); }
            catch (OperationCanceledException) { return; }
        }

        if (ct.IsCancellationRequested) return;
        await StartMediaElementAsync(
            preferProxy: hasProxyOnDisk,
            cloudQualityOverride: null,
            resumePosition: TimeSpan.Zero,
            ct);
    }

    private void ConfigureQualitySelectorUi(
        UnifiedFootageItem item,
        bool hasProxyOnDisk,
        string? originalVideoPath,
        bool isCloudStreamVideo)
    {
        _suppressComboEvent = true;
        PlaybackQualityCombo.Items.Clear();
        var loc = LocalizationService.Instance;

        if (item.IsVideo && hasProxyOnDisk && !string.IsNullOrWhiteSpace(originalVideoPath))
        {
            PlaybackQualityCombo.Items.Add(new ComboBoxItem { Content = loc["ViewerQualityLocalProxy"], Tag = "LocalProxy" });
            PlaybackQualityCombo.Items.Add(new ComboBoxItem { Content = loc["ViewerQualityLocalOrig"], Tag = "LocalOriginal" });
            PlaybackQualityCombo.SelectedIndex = 0;
            PlaybackQualityCombo.Visibility = Visibility.Visible;
            OriginalSourceBadge.Visibility = Visibility.Collapsed;
        }
        else if (isCloudStreamVideo)
        {
            PlaybackQualityCombo.Items.Add(new ComboBoxItem { Content = loc["ViewerQualityStreamAuto"], Tag = "Auto" });
            PlaybackQualityCombo.Items.Add(new ComboBoxItem { Content = loc["ViewerQualityStreamSaver"], Tag = "DataSaver" });
            PlaybackQualityCombo.Items.Add(new ComboBoxItem { Content = loc["ViewerQualityStreamStandard"], Tag = "StandardBuffered" });
            PlaybackQualityCombo.Items.Add(new ComboBoxItem { Content = loc["ViewerQualityStreamOriginal"], Tag = "Original" });

            var savedQuality = _viewModel?.Settings.CloudStreamQuality ?? CloudStreamQuality.Auto;
            PlaybackQualityCombo.SelectedIndex = savedQuality switch
            {
                CloudStreamQuality.DataSaver => 1,
                CloudStreamQuality.StandardBuffered => 2,
                CloudStreamQuality.Original => 3,
                _ => 0
            };

            PlaybackQualityCombo.Visibility = Visibility.Visible;
            OriginalSourceBadge.Visibility = Visibility.Collapsed;
        }
        else if (item.IsVideo && !string.IsNullOrWhiteSpace(originalVideoPath))
        {
            PlaybackQualityCombo.Visibility = Visibility.Collapsed;
            OriginalSourceBadge.Visibility = Visibility.Visible;
        }
        else
        {
            PlaybackQualityCombo.Visibility = Visibility.Collapsed;
            OriginalSourceBadge.Visibility = Visibility.Collapsed;
        }

        _suppressComboEvent = false;
    }

    private void OnViewModelLabelsUpdated(object? sender, EventArgs e)
    {
        if (Visibility != Visibility.Visible || _currentItem is null) return;
        DispatcherQueue.TryEnqueue(RefreshCurrentItemLabelUi);
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.LabelsUpdated -= OnViewModelLabelsUpdated;
        }
        _statusMorphTimer.Stop();
        _statusMorphStoryboard?.Stop();
        UnhookTransportControls();
    }

    private void OnOpenInDriveClicked(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_currentItem?.CloudWebViewLink))
        {
            Helpers.NativeFileDialogs.OpenUrlOffThread(_currentItem.CloudWebViewLink);
        }
    }

    private async void OnBackClicked(object sender, RoutedEventArgs e)
    {
        await CloseSmoothlyAsync();
    }

    private async Task CloseSmoothlyAsync()
    {
        if (_isClosing) return;
        _isClosing = true;

        _statusMorphTimer.Stop();
        _statusMorphStoryboard?.Stop();
        if (_isTopTagFlyoutOpen)
        {
            TopTagFlyout.Hide();
            _isTopTagFlyoutOpen = false;
        }

        _loadCts?.Cancel();
        StopMediaPlayback();
        CompositionMotionHelper.ResetMediaSlideTransition(ActiveMediaContentGrid, OutgoingTransitionImage);
        TelemetryMiniMap.ClearTrajectory();
        VideoPlayer.Visibility = Visibility.Collapsed;
        StillPreviewImage.Visibility = Visibility.Visible;

        await CompositionMotionHelper.AnimateOverlayCloseAsync(OverlayRootGrid, MediaStageContainer);

        if (_currentItem is not null)
        {
            CloseRequested?.Invoke(this, _currentItem);
        }
        else
        {
            Visibility = Visibility.Collapsed;
        }
        _isClosing = false;
    }

    private void StopMediaPlayback()
    {
        _hudSyncTimer.Stop();
        try
        {
            if (VideoPlayer.Source is not null)
            {
                VideoPlayer.MediaPlayer?.Pause();
                VideoPlayer.Source = null;
            }
            _activeMediaSource?.Dispose();
            _activeMediaSource = null;
            _activeCloudStream?.Dispose();
            _activeCloudStream = null;
            _activeKeyframeStream?.Dispose();
            _activeKeyframeStream = null;
            _activeLocalProxyStream?.Dispose();
            _activeLocalProxyStream = null;
        }
        catch
        {
        }
    }
}
