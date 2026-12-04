using System.Security.Cryptography;
using System.Text;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class FootageMoveServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public FootageMoveServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SkyVault_MoveTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task MoveBatch_LocalFileWithSidecars_MovesPrimarySrtAndProxy_AndRemovesOriginal()
    {
        string srcDir = Path.Combine(_tempRoot, "SourceCard");
        string dstDir = Path.Combine(_tempRoot, "DestFolder");
        Directory.CreateDirectory(srcDir);

        string srcMp4 = Path.Combine(srcDir, "DJI_0042.MP4");
        string srcSrt = Path.Combine(srcDir, "DJI_0042.SRT");
        string srcLrf = Path.Combine(srcDir, "DJI_0042.LRF");

        byte[] videoBytes = Encoding.UTF8.GetBytes("LOCAL_4K_DRONE_VIDEO_PAYLOAD_0042");
        await File.WriteAllBytesAsync(srcMp4, videoBytes);
        await File.WriteAllTextAsync(srcSrt, "1\n00:00:00,000 --> 00:00:01,000\nGPS(-8.84, 115.16)");
        await File.WriteAllBytesAsync(srcLrf, Encoding.UTF8.GetBytes("LOW_RES_PROXY_0042"));

        string md5 = Convert.ToHexString(MD5.HashData(videoBytes)).ToLowerInvariant();
        var captureLocal = new DateTime(2026, 11, 20, 16, 45, 10, DateTimeKind.Local);

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_0042.MP4",
            BaseName = "DJI_0042",
            MediaType = FootageMediaType.Video,
            SizeBytes = videoBytes.Length,
            Md5Checksum = md5,
            CaptureTimeLocal = captureLocal,
            LocalFilePath = srcMp4,
            LocalSrtPath = srcSrt,
            LocalProxyPath = srcLrf,
            SyncStatus = FootageSyncStatus.LocalOnly
        };

        var service = new FootageMoveService();
        var result = await service.ExecuteMoveBatchAsync(
            [item],
            dstDir,
            _ => null);

        Assert.Equal(1, result.MovedLocalCount);
        Assert.Equal(0, result.DownloadedCloudCount);
        Assert.Equal(0, result.FailedCount);

        string dstMp4 = Path.Combine(dstDir, "DJI_0042.MP4");
        string dstSrt = Path.Combine(dstDir, "DJI_0042.SRT");
        string dstLrf = Path.Combine(dstDir, "DJI_0042.LRF");

        Assert.True(File.Exists(dstMp4));
        Assert.True(File.Exists(dstSrt));
        Assert.True(File.Exists(dstLrf));
        Assert.Equal(videoBytes, await File.ReadAllBytesAsync(dstMp4));

        Assert.False(File.Exists(srcMp4));
        Assert.False(File.Exists(srcSrt));
        Assert.False(File.Exists(srcLrf));
    }

    [Fact]
    public async Task MoveBatch_CloudOnlyItem_DownloadsAndMovesToDestination_WithCompanionSrt()
    {
        string dstDir = Path.Combine(_tempRoot, "CloudExport");
        string cacheDir = Path.Combine(_tempRoot, "SrtCache");
        Directory.CreateDirectory(cacheDir);

        byte[] cloudVideoBytes = Encoding.UTF8.GetBytes("CLOUD_ONLY_DRONE_STREAM_DATA_173MB_SIMULATED");
        string cloudMd5 = Convert.ToHexString(MD5.HashData(cloudVideoBytes)).ToLowerInvariant();

        string cachedSrtFile = Path.Combine(cacheDir, "cloud_vid_1.srt");
        await File.WriteAllTextAsync(cachedSrtFile, "1\n00:00:00,000 --> 00:00:01,000\nALT: 120m");

        var captureLocal = new DateTime(2026, 11, 25, 9, 15, 0, DateTimeKind.Local);
        var cloudItem = new UnifiedFootageItem
        {
            FileName = "DJI_0108.MP4",
            BaseName = "DJI_0108",
            MediaType = FootageMediaType.Video,
            SizeBytes = cloudVideoBytes.Length,
            Md5Checksum = cloudMd5,
            CloudMd5Checksum = cloudMd5,
            CaptureTimeLocal = captureLocal,
            CloudFileId = "1IcowORYIfT_N4i4JYc1btMe3koDj_wMe",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "pilot@gmail.com",
            CloudHasCompanionSrt = true,
            SyncStatus = FootageSyncStatus.CloudOnly
        };

        var account = new GoogleAccountProfile
        {
            AccountId = "acc_1",
            Email = "pilot@gmail.com",
            AuthProvider = "Rclone"
        };

        var reports = new List<MoveProgressReport>();
        var service = new FootageMoveService();

        var result = await service.ExecuteMoveBatchAsync(
            [cloudItem],
            dstDir,
            _ => account,
            progress: new Progress<MoveProgressReport>(r => reports.Add(r)),
            customCloudDownloader: async (_, _, tempPath, onProgress, ct) =>
            {
                await File.WriteAllBytesAsync(tempPath, cloudVideoBytes, ct);
                onProgress((cloudVideoBytes.Length, cloudVideoBytes.Length, 10_000_000));
                return cloudMd5;
            },
            customCloudSrtFetcher: (_, _, _) => Task.FromResult<string?>(cachedSrtFile));

        Assert.Equal(0, result.MovedLocalCount);
        Assert.Equal(1, result.DownloadedCloudCount);
        Assert.Equal(0, result.FailedCount);

        string finalMp4 = Path.Combine(dstDir, "DJI_0108.MP4");
        string finalSrt = Path.Combine(dstDir, "DJI_0108.SRT");

        Assert.True(File.Exists(finalMp4));
        Assert.True(File.Exists(finalSrt));
        Assert.Equal(cloudVideoBytes, await File.ReadAllBytesAsync(finalMp4));
        Assert.Empty(Directory.GetFiles(dstDir, "*.part"));
    }

    [Fact]
    public async Task MoveBatch_CollisionWithDifferentMd5_CreatesNumberedFileWithoutDataLoss()
    {
        string srcDir = Path.Combine(_tempRoot, "NewFlight");
        string dstDir = Path.Combine(_tempRoot, "Archive");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        byte[] existingBytes = Encoding.UTF8.GetBytes("OLDER_FLIGHT_CLIP_AT_DESTINATION");
        byte[] incomingBytes = Encoding.UTF8.GetBytes("NEWER_FLIGHT_CLIP_WITH_SAME_DJI_NAME_BUT_DIFFERENT_BYTES");

        string existingMp4 = Path.Combine(dstDir, "DJI_0001.MP4");
        await File.WriteAllBytesAsync(existingMp4, existingBytes);

        string srcMp4 = Path.Combine(srcDir, "DJI_0001.MP4");
        string srcSrt = Path.Combine(srcDir, "DJI_0001.SRT");
        await File.WriteAllBytesAsync(srcMp4, incomingBytes);
        await File.WriteAllTextAsync(srcSrt, "NEW_SRT");

        string incomingMd5 = Convert.ToHexString(MD5.HashData(incomingBytes)).ToLowerInvariant();

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_0001.MP4",
            BaseName = "DJI_0001",
            MediaType = FootageMediaType.Video,
            SizeBytes = incomingBytes.Length,
            Md5Checksum = incomingMd5,
            LocalFilePath = srcMp4,
            LocalSrtPath = srcSrt,
            SyncStatus = FootageSyncStatus.LocalOnly
        };

        var service = new FootageMoveService();
        var result = await service.ExecuteMoveBatchAsync([item], dstDir, _ => null);

        Assert.Equal(1, result.MovedLocalCount);
        Assert.Equal(0, result.FailedCount);

        // Existing file strictly untouched
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(existingMp4));

        // Incoming file & companion .SRT moved safely with " (1)" suffix
        string suffixedMp4 = Path.Combine(dstDir, "DJI_0001 (1).MP4");
        string suffixedSrt = Path.Combine(dstDir, "DJI_0001 (1).SRT");
        Assert.True(File.Exists(suffixedMp4));
        Assert.True(File.Exists(suffixedSrt));
        Assert.Equal(incomingBytes, await File.ReadAllBytesAsync(suffixedMp4));
        Assert.False(File.Exists(srcMp4));
    }

    [Fact]
    public async Task MoveBatch_ActiveUploadingLocalFile_CopiesToDestinationAndPreservesSourceStream()
    {
        string srcDir = Path.Combine(_tempRoot, "UploadingCard");
        string dstDir = Path.Combine(_tempRoot, "EditFolder");
        Directory.CreateDirectory(srcDir);

        string srcMp4 = Path.Combine(srcDir, "DJI_0077.MP4");
        byte[] content = Encoding.UTF8.GetBytes("CURRENTLY_UPLOADING_STREAM_CONTENT");
        await File.WriteAllBytesAsync(srcMp4, content);
        string md5 = Convert.ToHexString(MD5.HashData(content)).ToLowerInvariant();

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_0077.MP4",
            BaseName = "DJI_0077",
            MediaType = FootageMediaType.Video,
            SizeBytes = content.Length,
            Md5Checksum = md5,
            LocalFilePath = srcMp4,
            SyncStatus = FootageSyncStatus.Uploading
        };

        var service = new FootageMoveService();
        var result = await service.ExecuteMoveBatchAsync(
            [item],
            dstDir,
            _ => null,
            isPathActivelyUploading: _ => true);

        Assert.Equal(1, result.MovedLocalCount);
        Assert.True(File.Exists(Path.Combine(dstDir, "DJI_0077.MP4")));
        Assert.True(File.Exists(srcMp4)); // Preserved because active upload is streaming from it!
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true);
        }
        catch { }
    }
}
