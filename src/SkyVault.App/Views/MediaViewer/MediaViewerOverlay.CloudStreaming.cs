using Microsoft.UI.Xaml;
using SkyVault.App.Services;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Media.Core;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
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
}
