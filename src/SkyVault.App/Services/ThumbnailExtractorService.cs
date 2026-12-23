using System.Runtime.InteropServices.WindowsRuntime;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace SkyVault.App.Services;

public sealed record EnrichedMediaResult(string? ThumbnailPath, int Width, int Height, long DurationMs);

/// <summary>
/// Multi-tier, source-drive-cached media thumbnail and metadata extractor.
/// - Stores local thumbnails directly in <c>&lt;SourceRoot&gt;\.skyvault-cache\thumbs\</c> (hidden) for writable
///   local watched folders, with transparent fallback to <c>%LocalAppData%\SkyVault\LocalThumbs</c>.
/// - Rejects generic Windows shell icons and validates JPEG/PNG magic bytes + atomic commits.
/// - Falls back from Shell -> MediaComposition GPU frame grab -> Headless MediaPlayer D3D11 frame server
///   (and WIC embedded/downscaled decode for photos &amp; RAW DNG), guaranteeing every playable clip gets a thumbnail.
/// </summary>
public sealed class ThumbnailExtractorService
{
    private const uint TargetThumbWidth = 320;
    private const int FallbackSurfaceWidth = 320;
    private const int FallbackSurfaceHeight = 180;

    private readonly ThumbnailCachePathResolver _pathResolver;
    private readonly SemaphoreSlim _concurrencyGate = new(3, 3);
    private readonly SemaphoreSlim _playerFallbackGate = new(1, 1);

    public ThumbnailExtractorService(string? customAppLocalThumbDir = null)
    {
        _pathResolver = new ThumbnailCachePathResolver(customAppLocalThumbDir);
    }

    public string GetCanonicalThumbCachePath(string? md5Checksum, string? driveFileId, string fileName, long sizeBytes)
    {
        return _pathResolver.GetAppLocalCanonicalPath(md5Checksum, driveFileId, fileName, sizeBytes);
    }

    public string? TryResolveCachedThumbnail(UnifiedFootageItem item)
    {
        return _pathResolver.TryResolveExistingThumbnail(
            item.LocalDriveRoot,
            item.Md5Checksum ?? item.CloudMd5Checksum,
            item.CloudFileId,
            item.LocalRelativePath,
            item.FileName,
            item.SizeBytes,
            item.LocalLastWriteUtcTicks);
    }

    public string? TryResolveCachedThumbnail(string? md5Checksum, string? driveFileId, string fileName, long sizeBytes)
    {
        return _pathResolver.TryResolveExistingThumbnail(
            sourceRoot: null,
            md5Checksum,
            driveFileId,
            relativePath: null,
            fileName,
            sizeBytes,
            lastWriteUtcTicks: 0);
    }

    public bool IsManagedCachePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(_pathResolver.AppLocalThumbDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return full.Contains(
                $"{Path.DirectorySeparatorChar}{ThumbnailCachePathResolver.SourceCacheFolderName}{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts thumbnail and media dimensions strictly on background thread WITHOUT mutating UI-bound ObservableObjects.
    /// Caller applies returned values on the UI DispatcherQueue.
    /// </summary>
    public async Task<EnrichedMediaResult?> ExtractMetadataAndThumbnailOffThreadAsync(
        UnifiedFootageItem item,
        bool forceRegenerate = false,
        CancellationToken cancellationToken = default)
    {
        return await ExtractMetadataAndThumbnailOffThreadAsync(
            item.LocalFilePath ?? item.StagingFilePath,
            item.LocalProxyPath,
            item.CompanionThumbPath,
            item.LocalDriveRoot,
            item.LocalRelativePath,
            item.LocalLastWriteUtcTicks,
            item.IsRemovableSource,
            item.FileName,
            item.SizeBytes,
            item.Md5Checksum ?? item.CloudMd5Checksum,
            item.CloudFileId,
            item.IsVideo,
            item.Width,
            item.Height,
            item.DurationMs,
            forceRegenerate,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<EnrichedMediaResult?> ExtractMetadataAndThumbnailOffThreadAsync(
        string? localFilePath,
        string? localProxyPath,
        string? companionThumbPath,
        string? localDriveRoot,
        string? localRelativePath,
        long lastWriteUtcTicks,
        bool isRemovableSource,
        string fileName,
        long sizeBytes,
        string? md5Checksum,
        string? cloudFileId,
        bool isVideo,
        int existingWidth,
        int existingHeight,
        long existingDurationMs,
        bool forceRegenerate = false,
        CancellationToken cancellationToken = default)
    {
        bool hasPrimaryFile = !string.IsNullOrWhiteSpace(localFilePath) && File.Exists(localFilePath);
        bool hasProxyFile = !string.IsNullOrWhiteSpace(localProxyPath) && File.Exists(localProxyPath);
        if (!hasPrimaryFile && !hasProxyFile)
        {
            return null;
        }

        string? existingValidThumb = forceRegenerate
            ? null
            : _pathResolver.TryResolveExistingThumbnail(
                localDriveRoot,
                md5Checksum,
                cloudFileId,
                localRelativePath,
                fileName,
                sizeBytes,
                lastWriteUtcTicks);

        bool hasCachedThumb = !string.IsNullOrWhiteSpace(existingValidThumb);
        if (hasCachedThumb && existingWidth > 0 && (!isVideo || existingDurationMs > 0))
        {
            return new EnrichedMediaResult(existingValidThumb, existingWidth, existingHeight, existingDurationMs);
        }

        string destThumbPath = hasCachedThumb
            ? existingValidThumb!
            : _pathResolver.GetPreferredWritePath(
                localDriveRoot,
                isRemovableSource,
                md5Checksum,
                cloudFileId,
                localRelativePath,
                fileName,
                sizeBytes,
                lastWriteUtcTicks);

        int width = existingWidth;
        int height = existingHeight;
        long durationMs = existingDurationMs;

        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Always prefer primary .MP4/.MOV/.JPG/.DNG FIRST for shell properties & thumbnails;
            // custom .LRF/.LRV extensions lack Windows Shell handlers and previously caused silent thumbnail failures.
            string primaryOrFallback = hasPrimaryFile ? localFilePath! : localProxyPath!;
            StorageFile? primaryStorage = null;
            try
            {
                primaryStorage = await StorageFile.GetFileFromPathAsync(primaryOrFallback)
                    .AsTask(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                primaryStorage = null;
            }

            // 1. Read lightweight metadata (Width, Height, DurationMs) from primary file if missing
            if (primaryStorage is not null)
            {
                if (isVideo && (durationMs <= 0 || width <= 0))
                {
                    try
                    {
                        var videoProps = await primaryStorage.Properties.GetVideoPropertiesAsync()
                            .AsTask(cancellationToken).ConfigureAwait(false);
                        if (videoProps is not null)
                        {
                            if (videoProps.Width > 0) width = (int)videoProps.Width;
                            if (videoProps.Height > 0) height = (int)videoProps.Height;
                            if (videoProps.Duration.TotalMilliseconds > 0) durationMs = (long)videoProps.Duration.TotalMilliseconds;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
                else if (!isVideo && width <= 0)
                {
                    try
                    {
                        var imgProps = await primaryStorage.Properties.GetImagePropertiesAsync()
                            .AsTask(cancellationToken).ConfigureAwait(false);
                        if (imgProps is not null)
                        {
                            if (imgProps.Width > 0) width = (int)imgProps.Width;
                            if (imgProps.Height > 0) height = (int)imgProps.Height;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }

            // 2. Multi-tier thumbnail generation when not yet cached
            if (!hasCachedThumb)
            {
                string? savedPath = null;

                // Tier 0: Valid JPEG sidecar (.THM from drone cameras) -> fast atomic copy to .jpg cache
                if (!string.IsNullOrWhiteSpace(companionThumbPath) &&
                    ThumbnailCachePathResolver.IsValidCachedThumbnailFile(companionThumbPath, deleteIfCorrupt: false))
                {
                    try
                    {
                        byte[] thmBytes = await File.ReadAllBytesAsync(companionThumbPath, cancellationToken).ConfigureAwait(false);
                        savedPath = await TryCommitThumbBytesWithFallbackAsync(
                            destThumbPath,
                            localDriveRoot,
                            md5Checksum,
                            cloudFileId,
                            fileName,
                            sizeBytes,
                            thmBytes,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                // Tier 1: Windows Shell Thumbnailer on primary file (strictly rejecting generic Icons!)
                if (savedPath is null && primaryStorage is not null)
                {
                    byte[]? shellBytes = await TryExtractViaShellThumbnailAsync(primaryStorage, isVideo, cancellationToken)
                        .ConfigureAwait(false);
                    if (shellBytes is not null)
                    {
                        savedPath = await TryCommitThumbBytesWithFallbackAsync(
                            destThumbPath,
                            localDriveRoot,
                            md5Checksum,
                            cloudFileId,
                            fileName,
                            sizeBytes,
                            shellBytes,
                            cancellationToken).ConfigureAwait(false);
                    }
                }

                if (savedPath is null && isVideo)
                {
                    // Tier 2 (Video): MediaComposition GPU keyframe grab on primary .MP4/.MOV
                    if (hasPrimaryFile && IsStandardVideoExtension(localFilePath!))
                    {
                        var (bytes, mcW, mcH, mcDurMs) = await TryExtractVideoViaMediaCompositionAsync(
                            localFilePath!,
                            cancellationToken).ConfigureAwait(false);

                        if (mcW > 0 && width <= 0) width = mcW;
                        if (mcH > 0 && height <= 0) height = mcH;
                        if (mcDurMs > 0 && durationMs <= 0) durationMs = mcDurMs;

                        if (bytes is not null)
                        {
                            savedPath = await TryCommitThumbBytesWithFallbackAsync(
                                destThumbPath,
                                localDriveRoot,
                                md5Checksum,
                                cloudFileId,
                                fileName,
                                sizeBytes,
                                bytes,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }

                    // Tier 3 (Video): Headless MediaPlayer + D3D11 frame server (exact playback engine used by MediaViewerOverlay)
                    if (savedPath is null)
                    {
                        var candidates = new List<string>(2);
                        if (hasPrimaryFile) candidates.Add(localFilePath!);
                        if (hasProxyFile && !candidates.Contains(localProxyPath!, StringComparer.OrdinalIgnoreCase))
                        {
                            candidates.Add(localProxyPath!);
                        }

                        foreach (string videoCandidate in candidates)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var (bytes, mpW, mpH, mpDurMs) = await TryExtractVideoViaHeadlessPlayerAsync(
                                videoCandidate,
                                durationMs,
                                cancellationToken).ConfigureAwait(false);

                            if (mpW > 0 && width <= 0) width = mpW;
                            if (mpH > 0 && height <= 0) height = mpH;
                            if (mpDurMs > 0 && durationMs <= 0) durationMs = mpDurMs;

                            if (bytes is not null)
                            {
                                savedPath = await TryCommitThumbBytesWithFallbackAsync(
                                    destThumbPath,
                                    localDriveRoot,
                                    md5Checksum,
                                    cloudFileId,
                                    fileName,
                                    sizeBytes,
                                    bytes,
                                    cancellationToken).ConfigureAwait(false);
                                if (savedPath is not null) break;
                            }
                        }
                    }
                }
                else if (savedPath is null && !isVideo && hasPrimaryFile)
                {
                    // Tier 2 (Photo / RAW DNG): Direct WIC BitmapDecoder (embedded EXIF/DNG preview -> downscaled full decode)
                    var (bytes, wicW, wicH) = await TryExtractPhotoViaWicAsync(localFilePath!, cancellationToken)
                        .ConfigureAwait(false);

                    if (wicW > 0 && width <= 0) width = wicW;
                    if (wicH > 0 && height <= 0) height = wicH;

                    if (bytes is not null)
                    {
                        savedPath = await TryCommitThumbBytesWithFallbackAsync(
                            destThumbPath,
                            localDriveRoot,
                            md5Checksum,
                            cloudFileId,
                            fileName,
                            sizeBytes,
                            bytes,
                            cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!string.IsNullOrWhiteSpace(savedPath))
                {
                    destThumbPath = savedPath;
                    hasCachedThumb = true;
                }
            }

            if (!hasCachedThumb && width <= 0 && durationMs <= 0)
            {
                return null;
            }

            return new EnrichedMediaResult(hasCachedThumb ? destThumbPath : null, width, height, durationMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<string?> TryCommitThumbBytesWithFallbackAsync(
        string preferredDestPath,
        string? localDriveRoot,
        string? md5Checksum,
        string? cloudFileId,
        string fileName,
        long sizeBytes,
        byte[] imageBytes,
        CancellationToken ct)
    {
        if (imageBytes.Length < ThumbnailCachePathResolver.MinimumValidImageBytes ||
            !ThumbnailCachePathResolver.HasValidImageHeader(imageBytes))
        {
            return null;
        }

        try
        {
            if (await ThumbnailCachePathResolver.WriteImageBytesAtomicallyAsync(preferredDestPath, imageBytes, ct).ConfigureAwait(false))
            {
                return preferredDestPath;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Source drive may have become read-only or disconnected: mark read-only and fall back to app-local cache.
            if (!string.IsNullOrWhiteSpace(localDriveRoot))
            {
                _pathResolver.MarkSourceRootReadOnly(localDriveRoot);
            }
        }

        string appLocalFallback = _pathResolver.GetAppLocalCanonicalPath(md5Checksum, cloudFileId, fileName, sizeBytes);
        if (string.Equals(appLocalFallback, preferredDestPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            if (await ThumbnailCachePathResolver.WriteImageBytesAtomicallyAsync(appLocalFallback, imageBytes, ct).ConfigureAwait(false))
            {
                return appLocalFallback;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
        }

        return null;
    }

    private static async Task<byte[]?> TryExtractViaShellThumbnailAsync(
        StorageFile storageFile,
        bool isVideo,
        CancellationToken ct)
    {
        try
        {
            var mode = isVideo ? ThumbnailMode.VideosView : ThumbnailMode.PicturesView;
            using var thumb = await storageFile
                .GetThumbnailAsync(mode, TargetThumbWidth, ThumbnailOptions.ResizeThumbnail)
                .AsTask(ct).ConfigureAwait(false);

            if (thumb is null ||
                thumb.Size < ThumbnailCachePathResolver.MinimumValidImageBytes ||
                thumb.Type != ThumbnailType.Image)
            {
                return null;
            }

            byte[] bytes = new byte[thumb.Size];
            await thumb.ReadAsync(bytes.AsBuffer(), (uint)thumb.Size, InputStreamOptions.None)
                .AsTask(ct).ConfigureAwait(false);

            return ThumbnailCachePathResolver.HasValidImageHeader(bytes) ? bytes : null;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private static async Task<(byte[]? JpegBytes, int Width, int Height, long DurationMs)> TryExtractVideoViaMediaCompositionAsync(
        string videoFilePath,
        CancellationToken ct)
    {
        try
        {
            var storageFile = await StorageFile.GetFileFromPathAsync(videoFilePath).AsTask(ct).ConfigureAwait(false);
            var clip = await MediaClip.CreateFromFileAsync(storageFile).AsTask(ct).ConfigureAwait(false);

            int width = 0;
            int height = 0;
            long durationMs = (long)Math.Max(0, clip.OriginalDuration.TotalMilliseconds);
            try
            {
                var enc = clip.GetVideoEncodingProperties();
                if (enc is not null)
                {
                    width = (int)enc.Width;
                    height = (int)enc.Height;
                }
            }
            catch { }

            double totalSec = clip.OriginalDuration.TotalSeconds;
            double sampleSec = totalSec > 0.35
                ? Math.Min(1.0, Math.Max(0.1, totalSec * 0.12))
                : 0.0;

            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            using var frameStream = await composition
                .GetThumbnailAsync(
                    TimeSpan.FromSeconds(sampleSec),
                    (int)TargetThumbWidth,
                    0,
                    VideoFramePrecision.NearestKeyFrame)
                .AsTask(ct).ConfigureAwait(false);

            if (frameStream is null || frameStream.Size == 0)
            {
                return (null, width, height, durationMs);
            }

            var decoder = await BitmapDecoder.CreateAsync(frameStream).AsTask(ct).ConfigureAwait(false);
            using var softBmp = await decoder
                .GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore)
                .AsTask(ct).ConfigureAwait(false);

            byte[]? jpeg = await EncodeSoftwareBitmapToJpegBytesAsync(softBmp, ct).ConfigureAwait(false);
            return (jpeg, width, height, durationMs);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return (null, 0, 0, 0);
        }
    }

    private async Task<(byte[]? JpegBytes, int Width, int Height, long DurationMs)> TryExtractVideoViaHeadlessPlayerAsync(
        string videoFilePath,
        long fallbackDurationMs,
        CancellationToken ct)
    {
        await _playerFallbackGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string mime = HoverPreviewService.SniffContainerMimeType(videoFilePath);
            await using var fs = new FileStream(
                videoFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 65536,
                FileOptions.Asynchronous);

            using var mediaSource = MediaSource.CreateFromStream(fs.AsRandomAccessStream(), mime);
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

            using var openTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openTimeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            bool opened;
            try
            {
                opened = await openedTcs.Task.WaitAsync(openTimeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (null, 0, 0, 0);
            }

            if (!opened)
            {
                return (null, 0, 0, 0);
            }

            int natW = (int)player.PlaybackSession.NaturalVideoWidth;
            int natH = (int)player.PlaybackSession.NaturalVideoHeight;
            long durMs = (long)Math.Max(0, player.PlaybackSession.NaturalDuration.TotalMilliseconds);
            if (durMs <= 0 && fallbackDurationMs > 0) durMs = fallbackDurationMs;

            int surfW = FallbackSurfaceWidth;
            int surfH = (natW > 0 && natH > 0)
                ? Math.Clamp((int)Math.Round(surfW * (natH / (double)natW)), 90, 480)
                : FallbackSurfaceHeight;

            using var surfaceCapturer = D3D11OffscreenSurface.TryCreate(surfW, surfH);
            if (surfaceCapturer is null)
            {
                return (null, natW, natH, durMs);
            }

            var frameReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFrameAvailable(MediaPlayer sender, object args) => frameReadyTcs.TrySetResult(true);

            player.VideoFrameAvailable += OnFrameAvailable;
            try
            {
                double durSec = durMs / 1000.0;
                double seekSec = durSec > 0.4 ? Math.Min(1.0, Math.Max(0.1, durSec * 0.10)) : 0.0;
                player.PlaybackSession.Position = TimeSpan.FromSeconds(seekSec);

                using var frameTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                frameTimeoutCts.CancelAfter(TimeSpan.FromSeconds(7));

                try
                {
                    await frameReadyTcs.Task.WaitAsync(frameTimeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return (null, natW, natH, durMs);
                }

                player.CopyFrameToVideoSurface(surfaceCapturer.WinRtSurface);
                using var softBmp = surfaceCapturer.ReadBackToSoftwareBitmap();
                if (softBmp is null)
                {
                    return (null, natW, natH, durMs);
                }

                byte[]? jpeg = await EncodeSoftwareBitmapToJpegBytesAsync(softBmp, ct).ConfigureAwait(false);
                return (jpeg, natW, natH, durMs);
            }
            finally
            {
                player.VideoFrameAvailable -= OnFrameAvailable;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return (null, 0, 0, 0);
        }
        finally
        {
            _playerFallbackGate.Release();
        }
    }

    private static async Task<(byte[]? JpegBytes, int Width, int Height)> TryExtractPhotoViaWicAsync(
        string photoPath,
        CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(
                photoPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 65536,
                FileOptions.Asynchronous);

            var decoder = await BitmapDecoder.CreateAsync(fs.AsRandomAccessStream()).AsTask(ct).ConfigureAwait(false);
            int origW = (int)decoder.PixelWidth;
            int origH = (int)decoder.PixelHeight;

            // Fast path: use embedded EXIF/DNG preview thumbnail when big enough
            try
            {
                using var embeddedThumb = await decoder.GetThumbnailAsync().AsTask(ct).ConfigureAwait(false);
                if (embeddedThumb is not null && embeddedThumb.Size >= ThumbnailCachePathResolver.MinimumValidImageBytes)
                {
                    var thumbDecoder = await BitmapDecoder.CreateAsync(embeddedThumb).AsTask(ct).ConfigureAwait(false);
                    if (thumbDecoder.PixelWidth >= 160)
                    {
                        using var embeddedBmp = await thumbDecoder
                            .GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore)
                            .AsTask(ct).ConfigureAwait(false);
                        byte[]? embeddedJpeg = await EncodeSoftwareBitmapToJpegBytesAsync(embeddedBmp, ct).ConfigureAwait(false);
                        if (embeddedJpeg is not null)
                        {
                            return (embeddedJpeg, origW, origH);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            if (origW <= 0 || origH <= 0)
            {
                return (null, origW, origH);
            }

            uint scaledW = (uint)Math.Min(origW, (int)TargetThumbWidth);
            uint scaledH = (uint)Math.Max(1, Math.Round(origH * (scaledW / (double)origW)));

            var transform = new BitmapTransform
            {
                ScaledWidth = scaledW,
                ScaledHeight = scaledH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            using var softBmp = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);

            byte[]? jpeg = await EncodeSoftwareBitmapToJpegBytesAsync(softBmp, ct).ConfigureAwait(false);
            return (jpeg, origW, origH);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return (null, 0, 0);
        }
    }

    private static async Task<byte[]?> EncodeSoftwareBitmapToJpegBytesAsync(SoftwareBitmap bitmap, CancellationToken ct)
    {
        using var ras = new InMemoryRandomAccessStream();
        var propSet = new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(0.82f, Windows.Foundation.PropertyType.Single)
        };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, propSet)
            .AsTask(ct).ConfigureAwait(false);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);

        if (ras.Size < ThumbnailCachePathResolver.MinimumValidImageBytes)
        {
            return null;
        }

        ras.Seek(0);
        byte[] bytes = new byte[ras.Size];
        await ras.ReadAsync(bytes.AsBuffer(), (uint)ras.Size, InputStreamOptions.None)
            .AsTask(ct).ConfigureAwait(false);
        return bytes;
    }

    private static bool IsStandardVideoExtension(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);
    }
}
