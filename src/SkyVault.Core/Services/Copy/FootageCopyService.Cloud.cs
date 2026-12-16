using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class FootageCopyService
{
    private Task<string> DefaultDownloadCloudFileAsync(
        UnifiedFootageItem item,
        GoogleAccountProfile account,
        string tempDestinationPath,
        Action<(long BytesTransferred, long TotalBytes, double SpeedBytesPerSec)> onProgress,
        CancellationToken ct)
    {
        if (_cloudStreams is null)
        {
            throw new InvalidOperationException("Layanan CloudStreamService belum diinisialisasi untuk mengunduh file cloud.");
        }

        string? expectedMd5 = !string.IsNullOrWhiteSpace(item.CloudMd5Checksum)
            ? item.CloudMd5Checksum
            : item.Md5Checksum;

        return _cloudStreams.DownloadCloudFileToPathAsync(
            account,
            item.CloudFileId!,
            item.CloudFolderPath,
            item.FileName,
            item.SizeBytes,
            expectedMd5,
            tempDestinationPath,
            onProgress,
            ct);
    }

    private Task<string?> DefaultFetchCloudSrtAsync(
        UnifiedFootageItem item,
        GoogleAccountProfile account,
        CancellationToken ct)
    {
        if (_cloudStreams is null || string.IsNullOrWhiteSpace(item.CloudFileId))
        {
            return Task.FromResult<string?>(null);
        }

        return _cloudStreams.TryFetchCompanionSrtAsync(account, item.CloudFileId, item.BaseName, ct);
    }

    private static async Task<string?> TryPlaceCloudCompanionSrtAsync(
        UnifiedFootageItem item,
        GoogleAccountProfile account,
        string destDirFull,
        string targetBaseName,
        CloudCompanionSrtFetchDelegate srtFetcher,
        CancellationToken ct)
    {
        if (!item.CloudHasCompanionSrt) return null;

        try
        {
            string destSrtPath = Path.Combine(destDirFull, $"{targetBaseName}.SRT");
            if (File.Exists(destSrtPath) && new FileInfo(destSrtPath).Length > 0)
            {
                return destSrtPath;
            }

            string? cachedSrt = await srtFetcher(item, account, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(cachedSrt) || !File.Exists(cachedSrt))
            {
                return null;
            }

            File.Copy(cachedSrt, destSrtPath, overwrite: true);
            PreserveCaptureTimestampsSafe(destSrtPath, item.CaptureTimeLocal);
            return destSrtPath;
        }
        catch
        {
            return null;
        }
    }
}
