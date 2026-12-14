using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkyVault.App.Converters;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay : UserControl
{
    private UnifiedFootageItem? _currentItem;
    private List<UnifiedFootageItem> _playlist = [];
    private int _currentIndex = -1;
    private const double BaseTelemetryBottomMargin = 18.0;
    private const double DefaultTransportBarClearance = 132.0;
    private const double TransportBarTopGap = 14.0;
    private const double MiniMapLeftMargin = 14.0;
    private const double TelemetryRightSafeMargin = 14.0;
    private const double TelemetryHorizontalGap = 12.0;
    private const double TelemetryStackedVerticalGap = 10.0;
    private const double TelemetryLayoutHysteresis = 16.0;

    private readonly bool _isComponentInitialized;
    private MainViewModel? _viewModel;
    private List<TelemetryFrame> _srtFrames = [];
    private DroneTrajectorySummary _currentTrajectory = DroneTrajectorySummary.Empty;
    private readonly DispatcherTimer _hudSyncTimer;
    private long _lastPositionSyncTick;

    // MediaTransportControls visibility & dynamic clearance tracking
    private FrameworkElement? _hookedTransportRoot;
    private VisualStateGroup? _transportVisibilityGroup;
    private FrameworkElement? _transportVisibilityBorder;
    private FrameworkElement? _transportControlPanelGrid;
    private long _opacityCallbackToken;
    private long _visibilityCallbackToken;
    private bool? _transportVisibleByState;
    private bool _isTransportStateTransitioning;
    private Vector3 _currentHudTranslation;
    private Vector3 _currentMapTranslation;
    private bool _isHudCompact;
    private bool _isMapStackedAboveHud;
    private double _measuredWideHudWidth = 560.0;
    private double _measuredCompactHudWidth = 316.0;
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
        TelemetryMiniMap.ExpandedStateChanged += OnTelemetryMiniMapExpandedChanged;
        Unloaded += OnOverlayUnloaded;
    }

    public async Task OpenItemAsync(
        UnifiedFootageItem item,
        MainViewModel viewModel,
        IReadOnlyList<UnifiedFootageItem>? customPlaylist = null)
    {
        _isClosing = false;
        _viewModel = viewModel;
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
        PositionCounterText.Text = $"{_currentIndex + 1} / {_playlist.Count}";
        PrevMediaBtn.IsEnabled = _currentIndex > 0;
        PrevMediaBtn.Opacity = _currentIndex > 0 ? 1.0 : 0.3;
        NextMediaBtn.IsEnabled = _currentIndex < _playlist.Count - 1;
        NextMediaBtn.Opacity = _currentIndex < _playlist.Count - 1 ? 1.0 : 0.3;

        var loc = LocalizationService.Instance;
        StatusPillBorder.Background = (Microsoft.UI.Xaml.Media.Brush)new SyncStatusToBadgeBrushConverter().Convert(item.SyncStatus, typeof(object), "", "");
        StatusPillText.Text = !string.IsNullOrWhiteSpace(item.CloudAccountEmail)
            ? loc.Format("ViewerSafeInAccountFormat", item.CloudAccountEmail)
            : (string)new SyncStatusToLabelConverter().Convert(item.SyncStatus, typeof(string), "", "");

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

    private async Task LoadSrtTelemetryInBackgroundAsync(UnifiedFootageItem item, CancellationToken ct)
    {
        if (_viewModel is null) return;

        try
        {
            string? srtPath = !string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath)
                ? item.LocalSrtPath
                : null;

            if (srtPath is null && !string.IsNullOrWhiteSpace(item.StagingFilePath))
            {
                string stagedSrt = Path.ChangeExtension(item.StagingFilePath, ".SRT");
                if (File.Exists(stagedSrt))
                {
                    srtPath = stagedSrt;
                }
            }

            if (srtPath is null && item.CloudHasCompanionSrt && !string.IsNullOrWhiteSpace(item.CloudFileId))
            {
                var acc = ResolveCloudAccount(item);
                if (acc is not null)
                {
                    srtPath = await _viewModel.CloudStreams.TryFetchCompanionSrtAsync(
                        acc,
                        item.CloudFileId,
                        item.BaseName,
                        ct).ConfigureAwait(false);
                }
            }

            if (!string.IsNullOrWhiteSpace(srtPath) && File.Exists(srtPath) && !ct.IsCancellationRequested)
            {
                var (parsed, trajectory) = await Task.Run(async () =>
                {
                    var frames = await _viewModel.SrtParser.ParseFileAsync(srtPath, ct).ConfigureAwait(false);
                    var builtTrajectory = TelemetryTrajectoryBuilder.Build(frames);
                    return (frames, builtTrajectory);
                }, ct).ConfigureAwait(false);

                if (!ct.IsCancellationRequested && _currentItem?.UniqueKey == item.UniqueKey)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_currentItem?.UniqueKey != item.UniqueKey) return;
                        _srtFrames = parsed;
                        _currentTrajectory = trajectory;

                        TimeSpan initialPos = VideoPlayer.MediaPlayer?.PlaybackSession?.Position ?? TimeSpan.Zero;
                        if (_currentTrajectory.HasValidCoordinates)
                        {
                            TelemetryMiniMap.SetTrajectory(_currentTrajectory, initialPos);
                        }
                        else
                        {
                            TelemetryMiniMap.ClearTrajectory();
                        }

                        UpdateHudVisibility();
                        if (_srtFrames.Count > 0)
                        {
                            var initialFrame = SrtTelemetryParser.FindFrameAt(_srtFrames, initialPos) ?? _srtFrames[0];
                            ApplyTelemetryFrameToHud(initialFrame);
                            if (VideoPlayer.Visibility == Visibility.Visible)
                            {
                                _hudSyncTimer.Start();
                            }
                        }
                    });
                }
            }
        }
        catch
        {
        }
    }

    private GoogleAccountProfile? ResolveCloudAccount(UnifiedFootageItem item)
    {
        if (_viewModel is null) return null;
        return _viewModel.Accounts.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
               ?? _viewModel.Accounts.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
               ?? _viewModel.ActiveTargetAccount
               ?? _viewModel.Accounts.FirstOrDefault();
    }

    private async Task StartMediaElementAsync(
        bool preferProxy,
        CloudStreamQuality? cloudQualityOverride,
        TimeSpan resumePosition,
        CancellationToken ct)
    {
        StopMediaPlayback();
        if (_currentItem is null || _viewModel is null) return;

        var item = _currentItem;
        _pendingResumePosition = resumePosition;
        _keepNoticeBrieflyOnOpen = false;

        if (!item.IsVideo)
        {
            VideoPlayer.Visibility = Visibility.Collapsed;
            StillPreviewImage.Visibility = Visibility.Visible;

            if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
            {
                var acc = ResolveCloudAccount(item);
                if (acc is not null && !string.IsNullOrWhiteSpace(item.CloudFileId))
                {
                    CloudOnlyNoticeText.Text = LocalizationService.Instance["ViewerLoadingFullPhoto"];
                    CloudOnlyNotice.Visibility = Visibility.Visible;

                    string? downloadedPhoto = await Task.Run(
                        () => _viewModel.CloudStreams.TryDownloadCloudPhotoAsync(acc, item.CloudFileId, item.FileName, ct),
                        ct);

                    if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey) return;
                    CloudOnlyNotice.Visibility = Visibility.Collapsed;

                    if (!string.IsNullOrWhiteSpace(downloadedPhoto) && File.Exists(downloadedPhoto))
                    {
                        StillPreviewImage.Source = new BitmapImage(new Uri(downloadedPhoto, UriKind.Absolute));
                    }
                }
            }
            return;
        }

        string? proxyPath = !string.IsNullOrWhiteSpace(item.LocalProxyPath) && File.Exists(item.LocalProxyPath)
            ? item.LocalProxyPath
            : null;
        string? origPath = GetOriginalVideoPath(item);

        string? chosenLocalPath = (preferProxy && proxyPath is not null)
            ? proxyPath
            : (origPath ?? proxyPath);

        if (!string.IsNullOrWhiteSpace(chosenLocalPath) && File.Exists(chosenLocalPath))
        {
            CloudOnlyNotice.Visibility = Visibility.Collapsed;
            VideoPlayer.Visibility = Visibility.Visible;
            _transportVisibleByState = true;
            UpdateTelemetryVerticalOffset(forceImmediate: true);

            EnsureMediaFailedHook();
            string ext = Path.GetExtension(chosenLocalPath);
            if (ext.Equals(".lrv", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".lrf", StringComparison.OrdinalIgnoreCase))
            {
                string sniffedMime = HoverPreviewService.SniffContainerMimeType(chosenLocalPath);
                _activeLocalProxyStream = new FileStream(chosenLocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                _activeMediaSource = MediaSource.CreateFromStream(_activeLocalProxyStream.AsRandomAccessStream(), sniffedMime);
            }
            else
            {
                _activeMediaSource = MediaSource.CreateFromUri(new Uri(chosenLocalPath, UriKind.Absolute));
            }

            VideoPlayer.Source = _activeMediaSource;
            if (_srtFrames.Count > 0)
            {
                _hudSyncTimer.Start();
            }
            return;
        }

        // Direct In-App Cloud Streaming with Stream Quality Control
        var cloudAcc = ResolveCloudAccount(item);
        if (cloudAcc is not null && CloudStreamService.IsRealGoogleDriveFileId(item.CloudFileId) && item.SizeBytes > 0)
        {
            var effectiveQuality = cloudQualityOverride ?? _viewModel.Settings.CloudStreamQuality;
            await StartCloudVideoStreamAsync(item, cloudAcc, effectiveQuality, ct);
        }
        else
        {
            VideoPlayer.Visibility = Visibility.Collapsed;
            StillPreviewImage.Visibility = Visibility.Visible;
            CloudOnlyNoticeText.Text = cloudAcc is null
                ? LocalizationService.Instance["ViewerSourceAccountDisconnected"]
                : LocalizationService.Instance["ViewerDriveIdNotSynced"];
            CloudOnlyNotice.Visibility = Visibility.Visible;
        }
    }

    private async Task StartCloudVideoStreamAsync(
        UnifiedFootageItem item,
        GoogleAccountProfile cloudAcc,
        CloudStreamQuality quality,
        CancellationToken ct)
    {
        if (_viewModel is null) return;

        VideoPlayer.Visibility = Visibility.Visible;
        CloudOnlyNotice.Visibility = Visibility.Visible;
        _transportVisibleByState = true;
        UpdateTelemetryVerticalOffset(forceImmediate: true);
        EnsureMediaFailedHook();

        try
        {
            // 1. Data-Saver Mode (-95% Quota): Faststart Virtual Keyframe MP4 Stream
            if (quality == CloudStreamQuality.DataSaver)
            {
                bool startedSaver = await TryStartDataSaverKeyframeStreamAsync(
                    item,
                    cloudAcc,
                    autoSwitchedReason: null,
                    ct);
                if (startedSaver) return;
                // Fallback if unusual container
            }

            // 2. For Auto or StandardBuffered: first check if a lightweight companion proxy (.LRV / .LRF) exists in Google Drive
            if (quality is CloudStreamQuality.Auto or CloudStreamQuality.StandardBuffered)
            {
                CloudOnlyNoticeText.Text = LocalizationService.Instance.Format("ViewerConnectingAccountStreamFormat", cloudAcc.Email);
                var cloudProxy = await Task.Run(
                    () => _viewModel.CloudStreams.TryFindCompanionProxyFileAsync(cloudAcc, item.CloudFileId!, item.BaseName, ct),
                    ct);

                if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey) return;

                if (cloudProxy is { SizeBytes: > 0 } proxyInfo)
                {
                    CloudOnlyNoticeText.Text = LocalizationService.Instance.Format("ViewerPlayingCloudProxyFormat", UnifiedFootageItem.FormatBytes(proxyInfo.SizeBytes));
                    _activeCloudStream = new GoogleDriveSeekableStream(
                        _viewModel.CloudStreams,
                        cloudAcc,
                        proxyInfo.ProxyFileId,
                        proxyInfo.SizeBytes,
                        blockSizeBytes: 1024 * 1024,
                        maxCachedBlocks: 8,
                        enableReadAhead: true,
                        prefetchAheadBlocks: 3);

                    await Task.Run(() => _activeCloudStream.PrebufferInitialAsync(1024 * 1024, null, ct), ct);
                    if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey) return;

                    _activeMediaSource = MediaSource.CreateFromStream(_activeCloudStream, "video/mp4");
                    VideoPlayer.Source = _activeMediaSource;
                    if (_srtFrames.Count > 0) _hudSyncTimer.Start();
                    return;
                }
            }

            // 3. Auto Mode Network Speed Probe vs Video Bitrate
            if (quality == CloudStreamQuality.Auto)
            {
                CloudOnlyNoticeText.Text = LocalizationService.Instance["ViewerMeasuringNetSpeed"];
                var candidateStream = new GoogleDriveSeekableStream(
                    _viewModel.CloudStreams,
                    cloudAcc,
                    item.CloudFileId!,
                    item.SizeBytes,
                    blockSizeBytes: 4 * 1024 * 1024,
                    maxCachedBlocks: 9,
                    enableReadAhead: true,
                    prefetchAheadBlocks: 4);

                await Task.Run(() => candidateStream.PrebufferInitialAsync(
                    4 * 1024 * 1024,
                    pct => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_currentItem?.UniqueKey == item.UniqueKey)
                        {
                            CloudOnlyNoticeText.Text = LocalizationService.Instance.Format("ViewerPreparingAdaptiveBufferFormat", pct);
                        }
                    }),
                    ct), ct);

                if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey)
                {
                    candidateStream.Dispose();
                    return;
                }

                double durationSec = item.DurationMs > 500 ? (item.DurationMs / 1000.0) : 30.0;
                double clipBytesPerSec = item.SizeBytes / Math.Max(1.0, durationSec);
                double netBytesPerSec = candidateStream.MeasuredThroughputBytesPerSec;

                // If network speed is significantly below raw 2.7K/4K bitrate (< 72%), auto-engage Data-Saver so video doesn't stutter!
                if (netBytesPerSec > 10_000 && clipBytesPerSec > 1_500_000 && netBytesPerSec < (clipBytesPerSec * 0.72))
                {
                    candidateStream.Dispose();
                    string reason = LocalizationService.Instance.Format("ViewerAutoDataSaverReasonFormat", UnifiedFootageItem.FormatBytes((long)netBytesPerSec));
                    bool switched = await TryStartDataSaverKeyframeStreamAsync(item, cloudAcc, reason, ct);
                    if (switched) return;

                    // Recreate if non-MP4 fallback needed
                    candidateStream = new GoogleDriveSeekableStream(
                        _viewModel.CloudStreams,
                        cloudAcc,
                        item.CloudFileId!,
                        item.SizeBytes,
                        blockSizeBytes: 4 * 1024 * 1024,
                        maxCachedBlocks: 9,
                        enableReadAhead: true,
                        prefetchAheadBlocks: 4);
                }

                _activeCloudStream = candidateStream;
            }
            else if (quality == CloudStreamQuality.StandardBuffered)
            {
                // 4. Standard Buffered Mode: Deep 12 MB parallel pre-buffer + 40 MB 4-lane sliding cache for bursty Wi-Fi
                _activeCloudStream = new GoogleDriveSeekableStream(
                    _viewModel.CloudStreams,
                    cloudAcc,
                    item.CloudFileId!,
                    item.SizeBytes,
                    blockSizeBytes: 4 * 1024 * 1024,
                    maxCachedBlocks: 10,
                    enableReadAhead: true,
                    prefetchAheadBlocks: 4);

                long prebufferBytes = Math.Min(item.SizeBytes, 12L * 1024 * 1024);
                await Task.Run(() => _activeCloudStream.PrebufferInitialAsync(
                    prebufferBytes,
                    pct => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_currentItem?.UniqueKey == item.UniqueKey)
                        {
                            CloudOnlyNoticeText.Text = LocalizationService.Instance.Format("ViewerLoadingSmoothBufferFormat", UnifiedFootageItem.FormatBytes(prebufferBytes), pct);
                        }
                    }),
                    ct), ct);

                if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey) return;
            }
            else
            {
                // 5. Original Raw Mode: Fast 4 MB warm + 4-lane parallel HTTP/2 streaming
                CloudOnlyNoticeText.Text = LocalizationService.Instance.Format("ViewerStreamingOriginalFormat", item.ResolutionBadge);
                _activeCloudStream = new GoogleDriveSeekableStream(
                    _viewModel.CloudStreams,
                    cloudAcc,
                    item.CloudFileId!,
                    item.SizeBytes,
                    blockSizeBytes: 4 * 1024 * 1024,
                    maxCachedBlocks: 8,
                    enableReadAhead: true,
                    prefetchAheadBlocks: 4);

                await Task.Run(() => _activeCloudStream.PrebufferInitialAsync(4 * 1024 * 1024, null, ct), ct);
                if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey) return;
            }

            string mime = Path.GetExtension(item.FileName).Equals(".mov", StringComparison.OrdinalIgnoreCase)
                ? "video/quicktime"
                : "video/mp4";

            _activeMediaSource = MediaSource.CreateFromStream(_activeCloudStream!, mime);
            VideoPlayer.Source = _activeMediaSource;

            if (_srtFrames.Count > 0)
            {
                _hudSyncTimer.Start();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            CloudOnlyNoticeText.Text = LocalizationService.Instance.Format("ViewerStreamErrorFormat", ex.Message);
            CloudOnlyNotice.Visibility = Visibility.Visible;
        }
    }

    private async Task<bool> TryStartDataSaverKeyframeStreamAsync(
        UnifiedFootageItem item,
        GoogleAccountProfile cloudAcc,
        string? autoSwitchedReason,
        CancellationToken ct)
    {
        if (_viewModel is null) return false;

        CloudOnlyNoticeText.Text = autoSwitchedReason ?? LocalizationService.Instance["ViewerPreparingDataSaver"];
        CloudOnlyNotice.Visibility = Visibility.Visible;

        var index = await Task.Run(
            () => Mp4CloudKeyframeService.GetOrFetchVideoIndexAsync(
                _viewModel.CloudStreams,
                cloudAcc,
                item.CloudFileId!,
                item.SizeBytes,
                ct),
            ct);

        if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey || index is null)
        {
            return false;
        }

        var plan = Mp4CloudKeyframeService.BuildStreamingKeyframePlan(index, maxTargetBytesPerSecond: 420 * 1024);
        if (plan is null) return false;

        var kfStream = new CloudVirtualKeyframeStream(_viewModel.CloudStreams, cloudAcc, item.CloudFileId!, plan);
        await Task.Run(() => kfStream.WarmInitialSlicesAsync(3, ct), ct);

        if (ct.IsCancellationRequested || _currentItem?.UniqueKey != item.UniqueKey)
        {
            kfStream.Dispose();
            return false;
        }

        int savedPct = item.SizeBytes > 0
            ? (int)Math.Clamp(100 - ((plan.TotalCloudPayloadBytes * 100) / item.SizeBytes), 50, 99)
            : 95;

        CloudOnlyNoticeText.Text = autoSwitchedReason ??
            LocalizationService.Instance.Format(
                "ViewerDataSaverActiveFormat",
                UnifiedFootageItem.FormatBytes(plan.TotalCloudPayloadBytes),
                item.FormattedSize,
                savedPct);
        _keepNoticeBrieflyOnOpen = true;

        _activeKeyframeStream = kfStream;
        _activeMediaSource = MediaSource.CreateFromStream(_activeKeyframeStream, "video/mp4");
        VideoPlayer.Source = _activeMediaSource;

        if (_srtFrames.Count > 0)
        {
            _hudSyncTimer.Start();
        }
        return true;
    }

    private void EnsureMediaFailedHook()
    {
        if (VideoPlayer.MediaPlayer is null)
        {
            VideoPlayer.SetMediaPlayer(new MediaPlayer { AutoPlay = true });
        }

        VideoPlayer.MediaPlayer!.MediaFailed -= OnMediaPlayerFailed;
        VideoPlayer.MediaPlayer.MediaFailed += OnMediaPlayerFailed;
        VideoPlayer.MediaPlayer.MediaOpened -= OnMediaPlayerOpened;
        VideoPlayer.MediaPlayer.MediaOpened += OnMediaPlayerOpened;
        VideoPlayer.MediaPlayer.PlaybackSession.PositionChanged -= OnPlaybackPositionChanged;
        VideoPlayer.MediaPlayer.PlaybackSession.PositionChanged += OnPlaybackPositionChanged;
    }

    private void OnPlaybackPositionChanged(MediaPlaybackSession sender, object args)
    {
        if (_srtFrames.Count == 0 && !_currentTrajectory.HasValidCoordinates) return;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastPositionSyncTick) < 40) return;
        Volatile.Write(ref _lastPositionSyncTick, now);

        TimeSpan pos = sender.Position;
        DispatcherQueue.TryEnqueue(() => SyncTelemetryToPosition(pos));
    }

    private void OnMediaPlayerOpened(MediaPlayer sender, object args)
    {
        var resumeTarget = _pendingResumePosition;
        _pendingResumePosition = TimeSpan.Zero;
        bool keepBriefly = _keepNoticeBrieflyOnOpen;
        _keepNoticeBrieflyOnOpen = false;

        if (resumeTarget > TimeSpan.FromMilliseconds(250) &&
            sender.PlaybackSession.CanSeek &&
            resumeTarget < sender.PlaybackSession.NaturalDuration)
        {
            try { sender.PlaybackSession.Position = resumeTarget; } catch { }
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            EnsureTransportControlsHooked();
            UpdateTelemetryVerticalOffset();

            if (keepBriefly)
            {
                await Task.Delay(2400);
            }
            if (CloudOnlyNotice.Visibility == Visibility.Visible)
            {
                CloudOnlyNotice.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnMediaPlayerFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        AppDiagnosticsLogger.LogWarning(
            "MediaPlayer",
            $"Pemutaran media kendala ({args.Error}): {args.ErrorMessage}",
            _currentItem?.FileName);

        if (_triedFallbackForCurrent || _currentItem is null) return;
        _triedFallbackForCurrent = true;

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_currentItem is null) return;
            string? orig = GetOriginalVideoPath(_currentItem);
            if (!string.IsNullOrWhiteSpace(orig) && File.Exists(orig))
            {
                _suppressComboEvent = true;
                PlaybackQualityCombo.Visibility = Visibility.Collapsed;
                OriginalSourceBadge.Visibility = Visibility.Visible;
                _suppressComboEvent = false;
                await StartMediaElementAsync(
                    preferProxy: false,
                    cloudQualityOverride: null,
                    resumePosition: TimeSpan.Zero,
                    CancellationToken.None);
            }
            else if (!string.IsNullOrWhiteSpace(_currentItem.CloudFileId))
            {
                // If virtual keyframe stream encountered an exotic codec profile, fall back to direct range stream
                await StartMediaElementAsync(
                    preferProxy: false,
                    cloudQualityOverride: CloudStreamQuality.Original,
                    resumePosition: TimeSpan.Zero,
                    CancellationToken.None);
            }
        });
    }

    private static string? GetOriginalVideoPath(UnifiedFootageItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath))
            return item.LocalFilePath;
        if (!string.IsNullOrWhiteSpace(item.StagingFilePath) && File.Exists(item.StagingFilePath))
            return item.StagingFilePath;
        return null;
    }

    private async void OnPreviousMediaClicked(object sender, RoutedEventArgs e) => await StepMediaAsync(-1);
    private async void OnNextMediaClicked(object sender, RoutedEventArgs e) => await StepMediaAsync(+1);

    private async Task StepMediaAsync(int delta)
    {
        int nextIdx = _currentIndex + delta;
        if (nextIdx < 0 || nextIdx >= _playlist.Count) return;

        _currentIndex = nextIdx;
        var nextItem = _playlist[_currentIndex];

        // Capture current media preview for the outgoing slide layer before loading next poster
        var outgoingSource = StillPreviewImage.Source;
        if (outgoingSource is not null)
        {
            OutgoingTransitionImage.Source = outgoingSource;
            OutgoingTransitionImage.Visibility = Visibility.Visible;
        }
        else
        {
            OutgoingTransitionImage.Visibility = Visibility.Collapsed;
        }

        PrepareImmediatePreviewPoster(nextItem);
        CompositionMotionHelper.AnimateMediaSlideTransition(
            ActiveMediaContentGrid,
            OutgoingTransitionImage,
            isNext: delta > 0,
            viewportWidth: MediaViewportClipGrid.ActualWidth);

        await BindItemAndStartMediaAsync(nextItem, delayVideoDecodeMs: 220);
    }

    private async void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left:
                e.Handled = true;
                await StepMediaAsync(-1);
                break;
            case VirtualKey.Right:
                e.Handled = true;
                await StepMediaAsync(+1);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                await CloseSmoothlyAsync();
                break;
            case VirtualKey.Space:
                if (VideoPlayer.Visibility == Visibility.Visible && VideoPlayer.MediaPlayer is { } mp)
                {
                    e.Handled = true;
                    if (mp.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                        mp.Pause();
                    else
                        mp.Play();
                }
                break;
        }
    }

    private void OnHudSyncTick(object? sender, object e)
    {
        EnsureTransportControlsHooked();
        UpdateTelemetryVerticalOffset();

        if (VideoPlayer.MediaPlayer?.PlaybackSession is null) return;
        SyncTelemetryToPosition(VideoPlayer.MediaPlayer.PlaybackSession.Position);
    }

    private void SyncTelemetryToPosition(TimeSpan pos)
    {
        if (_srtFrames.Count > 0)
        {
            var frame = SrtTelemetryParser.FindFrameAt(_srtFrames, pos);
            if (frame is not null)
            {
                ApplyTelemetryFrameToHud(frame);
            }
        }

        if (_currentTrajectory.HasValidCoordinates && TelemetryMiniMap.Visibility == Visibility.Visible)
        {
            TelemetryMiniMap.UpdatePlaybackPosition(pos);
        }
    }

    private void ApplyTelemetryFrameToHud(TelemetryFrame frame)
    {
        HudAltText.Text = frame.RelativeAltitudeMeters.HasValue ? $"ALT (H): {frame.RelativeAltitudeMeters.Value:0.0} m" : "ALT (H): --";
        HudDistText.Text = frame.DistanceMeters.HasValue ? $"DIST (D): {frame.DistanceMeters.Value:0.0} m" : "DIST (D): --";
        HudSpeedText.Text = frame.SpeedMps.HasValue ? $"SPD (DS): {frame.SpeedMps.Value:0.0} m/s" : "SPD (DS): --";
        HudVertSpeedText.Text = frame.VerticalSpeedMps.HasValue ? $"V-SPD (HS): {frame.VerticalSpeedMps.Value:0.0} m/s" : "V-SPD (HS): --";
        HudGpsText.Text = frame.HasGps
            ? $"GPS: {frame.Latitude:0.00000}, {frame.Longitude:0.00000}"
            : LocalizationService.Instance["ViewerGpsUnavailable"];

        string iso = frame.Iso.HasValue ? $"ISO {frame.Iso.Value}" : "ISO --";
        string sh = !string.IsNullOrWhiteSpace(frame.Shutter) ? frame.Shutter : "--";
        string fn = frame.FNumber.HasValue ? $"f/{frame.FNumber.Value:0.0}" : "";
        string ev = frame.Ev.HasValue ? $"EV {frame.Ev.Value:+0.0;-0.0;0}" : "EV 0";
        HudCameraText.Text = $"{iso}  |  {sh}  {(string.IsNullOrEmpty(fn) ? "" : $"|  {fn}  ")}|  {ev}";
    }

    private async void OnPlaybackQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvent || _currentItem is null || PlaybackQualityCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not string tag)
        {
            return;
        }

        var prevCts = Interlocked.Exchange(ref _loadCts, new CancellationTokenSource());
        prevCts?.Cancel();
        prevCts?.Dispose();
        var ct = _loadCts!.Token;

        TimeSpan currentPos = VideoPlayer.MediaPlayer?.PlaybackSession?.Position ?? TimeSpan.Zero;
        _triedFallbackForCurrent = false;

        if (tag is "LocalProxy" or "LocalOriginal")
        {
            await StartMediaElementAsync(
                preferProxy: tag == "LocalProxy",
                cloudQualityOverride: null,
                resumePosition: currentPos,
                ct);
            return;
        }

        if (Enum.TryParse<CloudStreamQuality>(tag, ignoreCase: true, out var chosenCloudQuality))
        {
            if (_viewModel is not null)
            {
                _viewModel.Settings.CloudStreamQuality = chosenCloudQuality;
                var settingsSnap = _viewModel.Settings;
                _ = Task.Run(() => _viewModel.Database.SaveSettingsAsync(settingsSnap));
            }

            await StartMediaElementAsync(
                preferProxy: false,
                cloudQualityOverride: chosenCloudQuality,
                resumePosition: currentPos,
                ct);
        }
    }

    private void OnHudToggleChanged(object sender, RoutedEventArgs e) => UpdateHudVisibility();

    private void UpdateHudVisibility()
    {
        if (!_isComponentInitialized || TelemetryHudPanel is null || TelemetryMiniMap is null) return;

        bool hudEnabled = HudToggleBtn?.IsChecked == true;
        TelemetryHudPanel.Visibility = (hudEnabled && _srtFrames.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool shouldShowMap = hudEnabled && _currentTrajectory.HasValidCoordinates;
        TelemetryMiniMap.Visibility = shouldShowMap
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (shouldShowMap)
        {
            var pos = VideoPlayer?.MediaPlayer?.PlaybackSession?.Position ?? TimeSpan.Zero;
            TelemetryMiniMap.UpdatePlaybackPosition(pos);
        }

        EnsureTransportControlsHooked();
        UpdateTelemetryVerticalOffset();
    }

    private void OnMediaStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isComponentInitialized) return;
        EnsureTransportControlsHooked();
        UpdateTelemetryVerticalOffset();
    }

    private void OnMediaViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 1 && e.NewSize.Height > 1)
        {
            MediaViewportClipGrid.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
        }
    }

    private void OnTelemetryOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isComponentInitialized) return;
        UpdateTelemetryVerticalOffset();
    }

    private void OnTelemetryMiniMapExpandedChanged(object? sender, bool isExpanded)
    {
        if (!_isComponentInitialized) return;
        UpdateTelemetryVerticalOffset();
    }

    private void EnsureTransportControlsHooked()
    {
        if (!_isComponentInitialized ||
            VideoPlayer is null ||
            VideoPlayer.Visibility != Visibility.Visible ||
            VideoPlayer.TransportControls is not { } tc)
        {
            return;
        }

        if (VisualTreeHelper.GetChildrenCount(tc) == 0)
        {
            return;
        }

        if (VisualTreeHelper.GetChild(tc, 0) is not FrameworkElement tcRoot)
        {
            return;
        }

        if (ReferenceEquals(_hookedTransportRoot, tcRoot))
        {
            return;
        }

        UnhookTransportControls();
        _hookedTransportRoot = tcRoot;

        _transportVisibilityGroup = FindVisualStateGroupRecursive(tcRoot, "ControlPanelVisibilityStates");
        if (_transportVisibilityGroup is not null)
        {
            _transportVisibilityGroup.CurrentStateChanging += OnTransportVisibilityStateChanging;
            _transportVisibilityGroup.CurrentStateChanged += OnTransportVisibilityStateChanged;

            string? curName = _transportVisibilityGroup.CurrentState?.Name;
            if (!string.IsNullOrEmpty(curName))
            {
                _transportVisibleByState = !string.Equals(curName, "ControlPanelFadeOut", StringComparison.Ordinal);
            }
        }

        _transportVisibilityBorder = FindDescendantByName(tcRoot, "ControlPanel_ControlPanelVisibilityStates_Border");
        _transportControlPanelGrid = FindDescendantByName(tcRoot, "ControlPanelGrid") ?? _transportVisibilityBorder;

        if (_transportVisibilityBorder is not null)
        {
            _opacityCallbackToken = _transportVisibilityBorder.RegisterPropertyChangedCallback(
                UIElement.OpacityProperty,
                OnTransportBorderPropertyChanged);
            _visibilityCallbackToken = _transportVisibilityBorder.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty,
                OnTransportBorderPropertyChanged);
        }

        if (_transportControlPanelGrid is not null)
        {
            _transportControlPanelGrid.SizeChanged += OnTransportControlPanelSizeChanged;
        }
    }

    private void UnhookTransportControls()
    {
        if (_transportVisibilityGroup is not null)
        {
            _transportVisibilityGroup.CurrentStateChanging -= OnTransportVisibilityStateChanging;
            _transportVisibilityGroup.CurrentStateChanged -= OnTransportVisibilityStateChanged;
            _transportVisibilityGroup = null;
        }

        if (_transportVisibilityBorder is not null)
        {
            if (_opacityCallbackToken != 0)
            {
                _transportVisibilityBorder.UnregisterPropertyChangedCallback(UIElement.OpacityProperty, _opacityCallbackToken);
                _opacityCallbackToken = 0;
            }
            if (_visibilityCallbackToken != 0)
            {
                _transportVisibilityBorder.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityCallbackToken);
                _visibilityCallbackToken = 0;
            }
            _transportVisibilityBorder = null;
        }

        if (_transportControlPanelGrid is not null)
        {
            _transportControlPanelGrid.SizeChanged -= OnTransportControlPanelSizeChanged;
            _transportControlPanelGrid = null;
        }

        _hookedTransportRoot = null;
    }

    private void OnTransportVisibilityStateChanging(object sender, VisualStateChangedEventArgs e)
    {
        string? nextState = e.NewState?.Name;
        if (!string.IsNullOrEmpty(nextState))
        {
            _isTransportStateTransitioning = true;
            _transportVisibleByState = !string.Equals(nextState, "ControlPanelFadeOut", StringComparison.Ordinal);
            UpdateTelemetryVerticalOffset();
        }
    }

    private void OnTransportVisibilityStateChanged(object sender, VisualStateChangedEventArgs e)
    {
        _isTransportStateTransitioning = false;
        string? curState = e.NewState?.Name ?? _transportVisibilityGroup?.CurrentState?.Name;
        if (!string.IsNullOrEmpty(curState))
        {
            _transportVisibleByState = !string.Equals(curState, "ControlPanelFadeOut", StringComparison.Ordinal);
        }
        UpdateTelemetryVerticalOffset();
    }

    private void OnTransportBorderPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        UpdateTelemetryVerticalOffset();
    }

    private void OnTransportControlPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTelemetryVerticalOffset();
    }

    private bool IsMediaTransportBarCurrentlyVisible()
    {
        if (!_isComponentInitialized ||
            VideoPlayer is null ||
            VideoPlayer.Visibility != Visibility.Visible ||
            !VideoPlayer.AreTransportControlsEnabled)
        {
            return false;
        }

        if (_isTransportStateTransitioning && _transportVisibleByState.HasValue)
        {
            return _transportVisibleByState.Value;
        }

        if (_transportVisibilityGroup?.CurrentState?.Name is { Length: > 0 } stateName)
        {
            return !string.Equals(stateName, "ControlPanelFadeOut", StringComparison.Ordinal);
        }

        if (_transportVisibleByState.HasValue)
        {
            // Also cross-check border opacity if template already faded out before group hook
            if (_transportVisibilityBorder is not null &&
                (_transportVisibilityBorder.Visibility != Visibility.Visible || _transportVisibilityBorder.Opacity < 0.05))
            {
                return false;
            }
            return _transportVisibleByState.Value;
        }

        if (_transportVisibilityBorder is not null)
        {
            return _transportVisibilityBorder.Visibility == Visibility.Visible &&
                   _transportVisibilityBorder.Opacity >= 0.05;
        }

        return true;
    }

    private double MeasureTransportBarOccupiedBottomHeight()
    {
        if (MediaStageContainer is null) return DefaultTransportBarClearance;
        double stageH = MediaStageContainer.ActualHeight;
        if (_transportControlPanelGrid is not null && _transportControlPanelGrid.ActualHeight > 20.0 && stageH > 80.0)
        {
            try
            {
                Point topPt = _transportControlPanelGrid
                    .TransformToVisual(MediaStageContainer)
                    .TransformPoint(new Point(0, 0));
                double occupiedFromBottom = stageH - topPt.Y;
                if (occupiedFromBottom >= _transportControlPanelGrid.ActualHeight && occupiedFromBottom <= 260.0)
                {
                    return occupiedFromBottom;
                }
            }
            catch
            {
            }

            return _transportControlPanelGrid.ActualHeight + 20.0;
        }

        return DefaultTransportBarClearance;
    }

    private void ApplyHudCompactLayout(bool isCompact)
    {
        _isHudCompact = isCompact;

        if (isCompact)
        {
            TelemetryHudPanel.Padding = new Thickness(14, 9, 14, 9);
            HudContentStack.Spacing = 5;
            HudMetricsGrid.ColumnSpacing = 14;
            HudMetricsGrid.RowSpacing = 4;

            Grid.SetRow(HudAltGroup, 0);
            Grid.SetColumn(HudAltGroup, 0);
            Grid.SetRow(HudDistGroup, 0);
            Grid.SetColumn(HudDistGroup, 1);
            Grid.SetRow(HudSpeedGroup, 1);
            Grid.SetColumn(HudSpeedGroup, 0);
            Grid.SetRow(HudVertSpeedGroup, 1);
            Grid.SetColumn(HudVertSpeedGroup, 1);

            HudSecondaryPanel.Orientation = Orientation.Vertical;
            HudSecondaryPanel.Spacing = 2;

            HudAltText.FontSize = 12;
            HudDistText.FontSize = 12;
            HudSpeedText.FontSize = 12;
            HudVertSpeedText.FontSize = 12;
            HudGpsText.FontSize = 11;
            HudCameraText.FontSize = 11;
        }
        else
        {
            TelemetryHudPanel.Padding = new Thickness(20, 12, 20, 12);
            HudContentStack.Spacing = 6;
            HudMetricsGrid.ColumnSpacing = 20;
            HudMetricsGrid.RowSpacing = 0;

            Grid.SetRow(HudAltGroup, 0);
            Grid.SetColumn(HudAltGroup, 0);
            Grid.SetRow(HudDistGroup, 0);
            Grid.SetColumn(HudDistGroup, 1);
            Grid.SetRow(HudSpeedGroup, 0);
            Grid.SetColumn(HudSpeedGroup, 2);
            Grid.SetRow(HudVertSpeedGroup, 0);
            Grid.SetColumn(HudVertSpeedGroup, 3);

            HudSecondaryPanel.Orientation = Orientation.Horizontal;
            HudSecondaryPanel.Spacing = 20;

            HudAltText.FontSize = 13;
            HudDistText.FontSize = 13;
            HudSpeedText.FontSize = 13;
            HudVertSpeedText.FontSize = 13;
            HudGpsText.FontSize = 12;
            HudCameraText.FontSize = 12;
        }
    }

    private void UpdateTelemetryVerticalOffset(bool forceImmediate = false)
    {
        if (!_isComponentInitialized || TelemetryHudPanel is null || TelemetryMiniMap is null || MediaStageContainer is null) return;

        bool controlsVisible = IsMediaTransportBarCurrentlyVisible();
        float baseOffsetY = 0f;

        if (controlsVisible)
        {
            double occupiedBottom = MeasureTransportBarOccupiedBottomHeight();
            double desiredBottomDistance = occupiedBottom + TransportBarTopGap;
            double upwardShift = Math.Max(0.0, desiredBottomDistance - BaseTelemetryBottomMargin);
            baseOffsetY = -(float)Math.Round(upwardShift);
        }

        bool hudVisible = TelemetryHudPanel.Visibility == Visibility.Visible;
        bool mapVisible = TelemetryMiniMap.Visibility == Visibility.Visible;
        double stageW = MediaStageContainer.ActualWidth;
        double stageH = MediaStageContainer.ActualHeight;

        if (stageW > 60.0)
        {
            TelemetryHudPanel.MaxWidth = Math.Max(220.0, stageW - (MiniMapLeftMargin + TelemetryRightSafeMargin));
        }

        if (hudVisible && TelemetryHudPanel.ActualWidth > 120.0)
        {
            if (_isHudCompact)
            {
                _measuredCompactHudWidth = Math.Clamp(TelemetryHudPanel.ActualWidth, 230.0, 420.0);
            }
            else
            {
                _measuredWideHudWidth = Math.Clamp(TelemetryHudPanel.ActualWidth, 420.0, 740.0);
            }
        }

        double mapW = mapVisible ? TelemetryMiniMap.TargetWidth : 0.0;
        double mapRight = mapVisible ? (MiniMapLeftMargin + mapW) : 0.0;

        bool nextCompact = _isHudCompact;
        bool nextStacked = _isMapStackedAboveHud;

        if (stageW > 60.0 && hudVisible)
        {
            double fullAvailW = stageW - (MiniMapLeftMargin + TelemetryRightSafeMargin);
            double fullWideThreshold = _isHudCompact
                ? _measuredWideHudWidth + TelemetryLayoutHysteresis
                : _measuredWideHudWidth;

            if (mapVisible)
            {
                double availBesideMap = stageW - mapRight - TelemetryHorizontalGap - TelemetryRightSafeMargin;
                double stackThreshold = _isMapStackedAboveHud
                    ? _measuredCompactHudWidth + TelemetryLayoutHysteresis
                    : _measuredCompactHudWidth;
                double compactBesideThreshold = _isHudCompact
                    ? _measuredWideHudWidth + TelemetryLayoutHysteresis
                    : _measuredWideHudWidth;

                if (availBesideMap < stackThreshold)
                {
                    // Stage is too narrow for side-by-side even with compact HUD -> stack mini-map above HUD
                    nextStacked = true;
                    nextCompact = fullAvailW < fullWideThreshold;
                }
                else
                {
                    // Side-by-side fits -> switch HUD to compact 2x2 mode when wide single-row doesn't fit beside map
                    nextStacked = false;
                    nextCompact = availBesideMap < compactBesideThreshold;
                }
            }
            else
            {
                nextStacked = false;
                nextCompact = fullAvailW < fullWideThreshold;
            }
        }
        else
        {
            nextStacked = false;
            nextCompact = false;
        }

        bool compactChanged = nextCompact != _isHudCompact;
        if (compactChanged)
        {
            ApplyHudCompactLayout(nextCompact);
        }
        _isMapStackedAboveHud = nextStacked;

        float hudOffsetX = 0f;
        float mapOffsetY = baseOffsetY;

        if (stageW > 60.0 && hudVisible && mapVisible)
        {
            if (_isMapStackedAboveHud)
            {
                hudOffsetX = 0f;
                double hudH = (!compactChanged && TelemetryHudPanel.ActualHeight > 20.0)
                    ? TelemetryHudPanel.ActualHeight
                    : (_isHudCompact ? 94.0 : 66.0);
                double stackedShift = hudH + TelemetryStackedVerticalGap;
                mapOffsetY = baseOffsetY - (float)Math.Round(stackedShift);

                if (stageH > 120.0)
                {
                    double mapH = TelemetryMiniMap.TargetHeight;
                    double maxUpwardFromBottom = Math.Max(0.0, stageH - BaseTelemetryBottomMargin - mapH - 12.0);
                    float minOffsetY = -(float)Math.Round(maxUpwardFromBottom);
                    if (mapOffsetY < minOffsetY)
                    {
                        mapOffsetY = minOffsetY;
                    }
                }
            }
            else
            {
                double effectiveHudW = (!compactChanged && TelemetryHudPanel.ActualWidth > 120.0)
                    ? TelemetryHudPanel.ActualWidth
                    : (_isHudCompact ? _measuredCompactHudWidth : _measuredWideHudWidth);

                double centeredLeft = (stageW - effectiveHudW) * 0.5;
                double minHudLeft = mapRight + TelemetryHorizontalGap;

                if (centeredLeft < minHudLeft)
                {
                    double maxHudRight = stageW - TelemetryRightSafeMargin;
                    double remainingCenter = (minHudLeft + maxHudRight) * 0.5;
                    double minCenter = minHudLeft + (effectiveHudW * 0.5);
                    double maxCenter = maxHudRight - (effectiveHudW * 0.5);
                    double targetCenter = maxCenter >= minCenter
                        ? Math.Clamp(remainingCenter, minCenter, maxCenter)
                        : minCenter;

                    hudOffsetX = (float)Math.Round(targetCenter - (stageW * 0.5));
                }
            }
        }

        var targetHudVec = new Vector3(hudOffsetX, baseOffsetY, 0f);
        var targetMapVec = new Vector3(0f, mapOffsetY, 0f);

        bool hudDelta = Vector3.DistanceSquared(targetHudVec, _currentHudTranslation) >= 0.25f;
        bool mapDelta = Vector3.DistanceSquared(targetMapVec, _currentMapTranslation) >= 0.25f;

        if (!forceImmediate && !hudDelta && !mapDelta)
        {
            UpdatePrevButtonClearance();
            return;
        }

        _currentHudTranslation = targetHudVec;
        _currentMapTranslation = targetMapVec;

        if (forceImmediate)
        {
            var savedHudTrans = TelemetryHudPanel.TranslationTransition;
            var savedMapTrans = TelemetryMiniMap.TranslationTransition;
            TelemetryHudPanel.TranslationTransition = null;
            TelemetryMiniMap.TranslationTransition = null;

            TelemetryHudPanel.Translation = targetHudVec;
            TelemetryMiniMap.Translation = targetMapVec;

            TelemetryHudPanel.TranslationTransition = savedHudTrans;
            TelemetryMiniMap.TranslationTransition = savedMapTrans;
        }
        else
        {
            TelemetryHudPanel.Translation = targetHudVec;
            TelemetryMiniMap.Translation = targetMapVec;
        }

        UpdatePrevButtonClearance();
    }

    private void UpdatePrevButtonClearance()
    {
        if (!_isComponentInitialized || PrevMediaBtn is null || TelemetryMiniMap is null || MediaStageContainer is null) return;

        if (TelemetryMiniMap.Visibility != Visibility.Visible)
        {
            if (PrevMediaBtn.Translation.Y != 0f)
            {
                PrevMediaBtn.Translation = Vector3.Zero;
            }
            return;
        }

        double stageH = MediaStageContainer.ActualHeight;
        if (stageH <= 100.0) return;

        double outerH = stageH + 36.0; // MediaStageContainer Margin="18"
        double mapHeight = TelemetryMiniMap.TargetHeight;
        double mapTopFromOuterBottom = 18.0 + BaseTelemetryBottomMargin + (-_currentMapTranslation.Y) + mapHeight;
        double mapTopY = outerH - mapTopFromOuterBottom;
        double prevBtnBottomY = (outerH * 0.5) + 23.0;

        if (prevBtnBottomY > (mapTopY - 10.0))
        {
            float shiftUp = (float)Math.Round((mapTopY - 10.0) - prevBtnBottomY);
            PrevMediaBtn.Translation = new Vector3(0f, Math.Max(-220f, shiftUp), 0f);
        }
        else if (PrevMediaBtn.Translation.Y != 0f)
        {
            PrevMediaBtn.Translation = Vector3.Zero;
        }
    }

    private static VisualStateGroup? FindVisualStateGroupRecursive(DependencyObject root, string groupName)
    {
        if (root is FrameworkElement fe)
        {
            var groups = VisualStateManager.GetVisualStateGroups(fe);
            if (groups is not null)
            {
                foreach (var g in groups)
                {
                    if (string.Equals(g.Name, groupName, StringComparison.Ordinal))
                    {
                        return g;
                    }
                }
            }
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var found = FindVisualStateGroupRecursive(child, groupName);
            if (found is not null) return found;
        }

        return null;
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string targetName)
    {
        if (root is FrameworkElement fe && string.Equals(fe.Name, targetName, StringComparison.Ordinal))
        {
            return fe;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var found = FindDescendantByName(child, targetName);
            if (found is not null) return found;
        }

        return null;
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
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
