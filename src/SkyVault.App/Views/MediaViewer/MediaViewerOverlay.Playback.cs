using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SkyVault.App.Services;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
    private long _lastPositionSyncTick;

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
}
