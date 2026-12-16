using Microsoft.UI.Xaml;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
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
                            TelemetryHudPanel.ApplyFrame(initialFrame);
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
                TelemetryHudPanel.ApplyFrame(frame);
            }
        }

        if (_currentTrajectory.HasValidCoordinates && TelemetryMiniMap.Visibility == Visibility.Visible)
        {
            TelemetryMiniMap.UpdatePlaybackPosition(pos);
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
}
