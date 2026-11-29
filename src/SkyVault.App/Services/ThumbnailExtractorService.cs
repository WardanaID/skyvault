using System.Runtime.InteropServices.WindowsRuntime;
using SkyVault.Core.Models;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace SkyVault.App.Services;

public sealed record EnrichedMediaResult(string? ThumbnailPath, int Width, int Height, long DurationMs);

public sealed class ThumbnailExtractorService
{
    private readonly string _localThumbDir;
    private readonly SemaphoreSlim _concurrencyGate = new(3, 3);

    public ThumbnailExtractorService()
    {
        _localThumbDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault",
            "LocalThumbs");
        Directory.CreateDirectory(_localThumbDir);
    }

    public string GetCanonicalThumbCachePath(string? md5Checksum, string? driveFileId, string fileName, long sizeBytes)
    {
        string safeKey = !string.IsNullOrWhiteSpace(md5Checksum)
            ? md5Checksum.ToLowerInvariant()
            : (SkyVault.Core.Services.CloudStreamService.IsRealGoogleDriveFileId(driveFileId)
                ? driveFileId!
                : $"{Path.GetFileNameWithoutExtension(fileName)}_{sizeBytes}");
        return Path.Combine(_localThumbDir, $"{safeKey}.jpg");
    }

    public string? TryResolveCachedThumbnail(string? md5Checksum, string? driveFileId, string fileName, long sizeBytes)
    {
        if (!string.IsNullOrWhiteSpace(md5Checksum))
        {
            string byMd5 = Path.Combine(_localThumbDir, $"{md5Checksum.ToLowerInvariant()}.jpg");
            if (File.Exists(byMd5)) return byMd5;
        }

        if (!string.IsNullOrWhiteSpace(driveFileId))
        {
            string byId = Path.Combine(_localThumbDir, $"{driveFileId}.jpg");
            if (File.Exists(byId)) return byId;
        }

        string fallback = Path.Combine(_localThumbDir, $"{Path.GetFileNameWithoutExtension(fileName)}_{sizeBytes}.jpg");
        return File.Exists(fallback) ? fallback : null;
    }

    /// <summary>
    /// Extracts thumbnail and media dimensions strictly on background thread WITHOUT mutating UI-bound ObservableObjects.
    /// Caller applies returned values on the UI DispatcherQueue.
    /// </summary>
    public async Task<EnrichedMediaResult?> ExtractMetadataAndThumbnailOffThreadAsync(
        string? localFilePath,
        string? localProxyPath,
        string fileName,
        long sizeBytes,
        string? md5Checksum,
        bool isVideo,
        int existingWidth,
        int existingHeight,
        long existingDurationMs,
        CancellationToken cancellationToken = default)
    {
        string? candidateSource = !string.IsNullOrWhiteSpace(localProxyPath) && File.Exists(localProxyPath)
            ? localProxyPath
            : localFilePath;

        if (string.IsNullOrWhiteSpace(candidateSource) || !File.Exists(candidateSource))
        {
            return null;
        }

        string safeKey = !string.IsNullOrWhiteSpace(md5Checksum)
            ? md5Checksum
            : $"{Path.GetFileNameWithoutExtension(fileName)}_{sizeBytes}";

        string cachedThumbPath = Path.Combine(_localThumbDir, $"{safeKey}.jpg");
        bool hasCachedThumb = File.Exists(cachedThumbPath);

        if (hasCachedThumb && existingWidth > 0 && (!isVideo || existingDurationMs > 0))
        {
            return new EnrichedMediaResult(cachedThumbPath, existingWidth, existingHeight, existingDurationMs);
        }

        int width = existingWidth;
        int height = existingHeight;
        long durationMs = existingDurationMs;

        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StorageFile storageFile = await StorageFile.GetFileFromPathAsync(candidateSource).AsTask(cancellationToken).ConfigureAwait(false);

            if (isVideo && (durationMs <= 0 || width <= 0) &&
                !string.IsNullOrWhiteSpace(localFilePath) && File.Exists(localFilePath))
            {
                var primaryStorage = string.Equals(candidateSource, localFilePath, StringComparison.OrdinalIgnoreCase)
                    ? storageFile
                    : await StorageFile.GetFileFromPathAsync(localFilePath).AsTask(cancellationToken).ConfigureAwait(false);

                var videoProps = await primaryStorage.Properties.GetVideoPropertiesAsync().AsTask(cancellationToken).ConfigureAwait(false);
                if (videoProps is not null)
                {
                    if (videoProps.Width > 0) width = (int)videoProps.Width;
                    if (videoProps.Height > 0) height = (int)videoProps.Height;
                    if (videoProps.Duration.TotalMilliseconds > 0) durationMs = (long)videoProps.Duration.TotalMilliseconds;
                }
            }
            else if (!isVideo && width <= 0)
            {
                var imgProps = await storageFile.Properties.GetImagePropertiesAsync().AsTask(cancellationToken).ConfigureAwait(false);
                if (imgProps is not null)
                {
                    if (imgProps.Width > 0) width = (int)imgProps.Width;
                    if (imgProps.Height > 0) height = (int)imgProps.Height;
                }
            }

            if (!hasCachedThumb)
            {
                var mode = isVideo ? ThumbnailMode.VideosView : ThumbnailMode.PicturesView;
                using var thumb = await storageFile.GetThumbnailAsync(mode, 360, ThumbnailOptions.UseCurrentScale).AsTask(cancellationToken).ConfigureAwait(false);
                if (thumb is not null && thumb.Size > 0)
                {
                    byte[] bytes = new byte[thumb.Size];
                    await thumb.ReadAsync(bytes.AsBuffer(), (uint)thumb.Size, Windows.Storage.Streams.InputStreamOptions.None).AsTask(cancellationToken).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(cachedThumbPath, bytes, cancellationToken).ConfigureAwait(false);
                    hasCachedThumb = true;
                }
            }

            return new EnrichedMediaResult(hasCachedThumb ? cachedThumbPath : null, width, height, durationMs);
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
}
