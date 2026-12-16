using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class CopyFaultInjectionTests : FaultInjectionTestBase
{
    // =========================================================================
    // 6. COPY SERVICE FAULT INJECTION (DOWNLOAD FAILURE & CANCELLATION CLEANUP)
    // =========================================================================

    [Fact]
    public async Task CopyService_FaultInjection_CleansPartFilesOnCloudDownloadFailureAndCancellation()
    {
        string dstDir = Path.Combine(_tempDir, "CopyFaultDest");
        Directory.CreateDirectory(dstDir);

        var cloudItem = new UnifiedFootageItem
        {
            FileName = "DJI_CLOUD_FAIL.MP4",
            BaseName = "DJI_CLOUD_FAIL",
            MediaType = FootageMediaType.Video,
            SizeBytes = 1024,
            CloudFileId = "1RealCloudFileIdForCopy",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "pilot@gmail.com",
            SyncStatus = FootageSyncStatus.CloudOnly
        };

        var account = new GoogleAccountProfile { AccountId = "acc_1", Email = "pilot@gmail.com", AuthProvider = "Rclone" };
        var copySvc = new FootageCopyService();

        // 1. Mid-download I/O failure writes partial bytes then throws -> .part file MUST be cleaned & error reported
        var result = await copySvc.ExecuteCopyBatchAsync(
            [cloudItem],
            dstDir,
            _ => account,
            customCloudDownloader: async (_, _, tempPart, _, ct) =>
            {
                await File.WriteAllBytesAsync(tempPart, new byte[256], ct);
                throw new IOException("Simulated interrupted cloud download");
            });

        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Empty(Directory.GetFiles(dstDir));

        // 2. Cancellation during download propagates OperationCanceledException & cleans .part file
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            copySvc.ExecuteCopyBatchAsync(
                [cloudItem],
                dstDir,
                _ => account,
                customCloudDownloader: async (_, _, tempPart, _, ct) =>
                {
                    await File.WriteAllBytesAsync(tempPart, new byte[128], ct);
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return string.Empty;
                },
                cancellationToken: cts.Token));

        Assert.Empty(Directory.GetFiles(dstDir));
    }
}
