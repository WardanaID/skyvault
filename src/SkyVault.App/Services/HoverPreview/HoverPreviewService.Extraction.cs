using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SkyVault.App.Services;

public sealed partial class HoverPreviewService
{
    private static async Task<string[]?> TryExtractCloudViaKeyframeRemuxAsync(
        UnifiedFootageItem item,
        CloudStreamService cloudStreams,
        GoogleAccountProfile account,
        string targetDir,
        CancellationToken ct)
    {
        try
        {
            var mp4Index = await Mp4CloudKeyframeService.GetOrFetchVideoIndexAsync(
                cloudStreams,
                account,
                item.CloudFileId!,
                item.SizeBytes,
                ct).ConfigureAwait(false);

            if (mp4Index is null) return null;

            byte[]? miniMp4Bytes = await Mp4CloudKeyframeService.DownloadFullKeyframeClipBytesAsync(
                cloudStreams,
                account,
                item.CloudFileId!,
                mp4Index,
                SampleFractions,
                ct).ConfigureAwait(false);

            if (miniMp4Bytes is null || miniMp4Bytes.Length < 128) return null;

            string tempMp4 = Path.Combine(Path.GetTempPath(), $"sv_hover_{Guid.NewGuid():N}.mp4");
            try
            {
                await File.WriteAllBytesAsync(tempMp4, miniMp4Bytes, ct).ConfigureAwait(false);

                // Decode the 5 IDR frames (timestamps 0.2s, 1.2s, 2.2s, 3.2s, 4.2s) on GPU in ~35ms!
                var clipFrames = await TryExtractViaMediaClipAsync(tempMp4, targetDir, fixedOneSecCadence: true, ct).ConfigureAwait(false);
                if (clipFrames is not null) return clipFrames;

                using var memStream = new MemoryStream(miniMp4Bytes, writable: false);
                return await TryExtractFromRandomAccessStreamViaPlayerAsync(
                    memStream.AsRandomAccessStream(),
                    "video/mp4",
                    FrameCount,
                    fixedOneSecCadence: true,
                    targetDir,
                    ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(tempMp4)) File.Delete(tempMp4); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string[]?> TryExtractViaMediaClipAsync(
        string videoFilePath,
        string targetDir,
        bool fixedOneSecCadence,
        CancellationToken ct)
    {
        try
        {
            var storageFile = await StorageFile.GetFileFromPathAsync(videoFilePath).AsTask(ct).ConfigureAwait(false);
            var clip = await MediaClip.CreateFromFileAsync(storageFile).AsTask(ct).ConfigureAwait(false);
            double totalSec = clip.OriginalDuration.TotalSeconds;
            if (totalSec <= 0.15) return null;

            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            List<TimeSpan> timeStamps;
            if (fixedOneSecCadence)
            {
                timeStamps = Enumerable.Range(0, FrameCount)
                    .Select(i => TimeSpan.FromSeconds(Math.Min(totalSec - 0.05, i + 0.15)))
                    .ToList();
            }
            else
            {
                timeStamps = SampleFractions
                    .Select(f => TimeSpan.FromSeconds(Math.Clamp(totalSec * f, 0.05, Math.Max(0.05, totalSec - 0.1))))
                    .ToList();
            }

            var thumbStreams = await composition.GetThumbnailsAsync(
                timeStamps,
                PreviewWidth,
                PreviewHeight,
                fixedOneSecCadence ? VideoFramePrecision.NearestFrame : VideoFramePrecision.NearestKeyFrame).AsTask(ct).ConfigureAwait(false);

            if (thumbStreams is null || thumbStreams.Count < FrameCount) return null;

            Directory.CreateDirectory(targetDir);
            var savedPaths = new string[FrameCount];
            for (int i = 0; i < FrameCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var frameStream = thumbStreams[i];
                var decoder = await BitmapDecoder.CreateAsync(frameStream).AsTask(ct).ConfigureAwait(false);
                using var softBmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore).AsTask(ct).ConfigureAwait(false);

                string outFile = Path.Combine(targetDir, $"f{i}.jpg");
                await SaveSoftwareBitmapAsJpegAsync(softBmp, outFile, ct).ConfigureAwait(false);
                savedPaths[i] = outFile;
            }

            return savedPaths;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string[]?> TryExtractLocalViaHeadlessPlayerAsync(
        string localFilePath,
        long fallbackDurationMs,
        string targetDir,
        CancellationToken ct)
    {
        try
        {
            string mime = SniffContainerMimeType(localFilePath);
            await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            return await TryExtractFromRandomAccessStreamViaPlayerAsync(
                fs.AsRandomAccessStream(),
                mime,
                fallbackDurationMs / 1000.0,
                fixedOneSecCadence: false,
                targetDir,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public static string SniffContainerMimeType(string filePath)
    {
        try
        {
            Span<byte> header = stackalloc byte[16];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int n = fs.Read(header);
            if (n >= 1 && header[0] == 0x47)
            {
                return "video/mp2t";
            }
            if (n >= 12 && header.Slice(4, 4).SequenceEqual("ftyp"u8))
            {
                if (header.Slice(8, 2).SequenceEqual("qt"u8))
                {
                    return "video/quicktime";
                }
                return "video/mp4";
            }
        }
        catch
        {
        }

        return Path.GetExtension(filePath).Equals(".mov", StringComparison.OrdinalIgnoreCase)
            ? "video/quicktime"
            : "video/mp4";
    }

    private static async Task<string[]?> TryExtractFromCloudRangeStreamAsync(
        UnifiedFootageItem item,
        CloudStreamService cloudStreams,
        GoogleAccountProfile account,
        string targetDir,
        CancellationToken ct)
    {
        using var seekStream = new GoogleDriveSeekableStream(
            cloudStreams,
            account,
            item.CloudFileId!,
            item.SizeBytes,
            blockSizeBytes: 2 * 1024 * 1024,
            maxCachedBlocks: 8,
            enableReadAhead: false,
            prefetchAheadBlocks: 1);

        string mime = Path.GetExtension(item.FileName).Equals(".mov", StringComparison.OrdinalIgnoreCase)
            ? "video/quicktime"
            : "video/mp4";

        return await TryExtractFromRandomAccessStreamViaPlayerAsync(
            seekStream,
            mime,
            item.DurationMs / 1000.0,
            fixedOneSecCadence: false,
            targetDir,
            ct).ConfigureAwait(false);
    }

    private static async Task<string[]?> TryExtractFromRandomAccessStreamViaPlayerAsync(
        IRandomAccessStream stream,
        string mime,
        double fallbackDurationSec,
        bool fixedOneSecCadence,
        string targetDir,
        CancellationToken ct)
    {
        using var surfaceCapturer = D3D11OffscreenSurface.TryCreate(PreviewWidth, PreviewHeight);
        if (surfaceCapturer is null) return null;

        using var mediaSource = MediaSource.CreateFromStream(stream, mime);
        using var player = new MediaPlayer
        {
            IsVideoFrameServerEnabled = true,
            IsMuted = true,
            AutoPlay = false
        };

        var openedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MediaOpened += (_, _) => openedTcs.TrySetResult(true);
        player.MediaFailed += (_, _) => openedTcs.TrySetResult(false);
        player.Source = mediaSource;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(18));

        bool opened;
        try
        {
            opened = await openedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        if (!opened) return null;

        double durationSec = player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (durationSec <= 0.2 && fallbackDurationSec > 0.2)
        {
            durationSec = fallbackDurationSec;
        }
        if (durationSec <= 0.2) return null;

        var bitmaps = new List<SoftwareBitmap>(FrameCount);
        try
        {
            for (int i = 0; i < FrameCount; i++)
            {
                ct.ThrowIfCancellationRequested();

                var frameReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnFrameAvailable(MediaPlayer sender, object args) => frameReadyTcs.TrySetResult(true);

                player.VideoFrameAvailable += OnFrameAvailable;
                try
                {
                    double targetSec = fixedOneSecCadence
                        ? Math.Min(durationSec - 0.05, i + 0.15)
                        : Math.Clamp(durationSec * SampleFractions[i], 0.05, Math.Max(0.05, durationSec - 0.15));

                    player.PlaybackSession.Position = TimeSpan.FromSeconds(targetSec);

                    using var frameWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    frameWaitCts.CancelAfter(TimeSpan.FromSeconds(12));
                    await frameReadyTcs.Task.WaitAsync(frameWaitCts.Token).ConfigureAwait(false);

                    player.CopyFrameToVideoSurface(surfaceCapturer.WinRtSurface);
                    var softBmp = surfaceCapturer.ReadBackToSoftwareBitmap();
                    if (softBmp is null) return null;
                    bitmaps.Add(softBmp);
                }
                finally
                {
                    player.VideoFrameAvailable -= OnFrameAvailable;
                }
            }

            Directory.CreateDirectory(targetDir);
            var savedPaths = new string[FrameCount];
            for (int i = 0; i < FrameCount; i++)
            {
                string outPath = Path.Combine(targetDir, $"f{i}.jpg");
                await SaveSoftwareBitmapAsJpegAsync(bitmaps[i], outPath, ct).ConfigureAwait(false);
                savedPaths[i] = outPath;
            }

            return savedPaths;
        }
        finally
        {
            foreach (var bmp in bitmaps)
            {
                bmp.Dispose();
            }
        }
    }

    private static async Task SaveSoftwareBitmapAsJpegAsync(SoftwareBitmap bitmap, string outputPath, CancellationToken ct)
    {
        string tempPath = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var ras = fs.AsRandomAccessStream();
                var propSet = new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(0.80f, Windows.Foundation.PropertyType.Single)
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, propSet).AsTask(ct).ConfigureAwait(false);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
            }
            File.Move(tempPath, outputPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }
}
