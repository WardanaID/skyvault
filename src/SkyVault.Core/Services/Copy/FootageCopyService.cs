using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Safely copies selected local drone footage (along with .SRT / .LRF / .LRV / .THM sidecars) to a target directory
/// without deleting original source files, or downloads Cloud-Only footage to a verified temporary file and places it into the target directory.
/// </summary>
public sealed partial class FootageCopyService
{
    private readonly CloudStreamService? _cloudStreams;

    public FootageCopyService(CloudStreamService? cloudStreams = null)
    {
        _cloudStreams = cloudStreams;
    }

    public async Task<BatchCopyResult> ExecuteCopyBatchAsync(
        IReadOnlyList<UnifiedFootageItem> items,
        string destinationFolder,
        Func<UnifiedFootageItem, GoogleAccountProfile?> accountResolver,
        IProgress<CopyProgressReport>? progress = null,
        CloudFileDownloadDelegate? customCloudDownloader = null,
        CloudCompanionSrtFetchDelegate? customCloudSrtFetcher = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder))
        {
            throw new ArgumentException("Direktori tujuan tidak boleh kosong.", nameof(destinationFolder));
        }

        string destDirFull = Path.GetFullPath(destinationFolder);
        Directory.CreateDirectory(destDirFull);

        var outcomes = new List<CopiedItemOutcome>(items.Count);
        var errors = new List<(string FileName, string ErrorMessage)>();
        int copiedLocalCount = 0;
        int downloadedCloudCount = 0;
        int alreadyThereCount = 0;

        long batchTotalBytes = items.Sum(i => Math.Max(0L, i.SizeBytes));
        long completedBatchBytes = 0;
        int totalCount = items.Count;

        CloudFileDownloadDelegate effectiveDownloader = customCloudDownloader ?? DefaultDownloadCloudFileAsync;
        CloudCompanionSrtFetchDelegate effectiveSrtFetcher = customCloudSrtFetcher ?? DefaultFetchCloudSrtAsync;

        for (int idx = 0; idx < totalCount; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[idx];
            int displayIndex = idx + 1;
            long itemExpectedSize = Math.Max(0L, item.SizeBytes);

            try
            {
                bool hasLocalFile = !string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath);
                bool hasStagingFallback = !hasLocalFile &&
                                          !string.IsNullOrWhiteSpace(item.StagingFilePath) &&
                                          File.Exists(item.StagingFilePath);

                if (hasLocalFile || hasStagingFallback)
                {
                    string activeLocalSource = Path.GetFullPath(hasLocalFile ? item.LocalFilePath! : item.StagingFilePath!);
                    var sourceInfo = new FileInfo(activeLocalSource);
                    long actualLength = sourceInfo.Length;
                    if (itemExpectedSize <= 0) itemExpectedSize = actualLength;

                    string? sourceParentDir = Path.GetDirectoryName(activeLocalSource);
                    if (hasLocalFile && PathsEqualNormalized(sourceParentDir, destDirFull))
                    {
                        alreadyThereCount++;
                        completedBatchBytes += itemExpectedSize;
                        progress?.Report(new CopyProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: false,
                            StageMessage: LocalizationService.Instance["CopySvcAlreadyAtDest"],
                            ItemBytesProcessed: actualLength,
                            ItemTotalBytes: actualLength,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        outcomes.Add(new CopiedItemOutcome(
                            item,
                            CopyItemSourceKind.AlreadyInDestination,
                            activeLocalSource,
                            item.LocalSrtPath,
                            item.LocalProxyPath,
                            item.Md5Checksum ?? string.Empty,
                            0));
                        continue;
                    }

                    string expectedMd5 = !string.IsNullOrWhiteSpace(item.Md5Checksum)
                        ? item.Md5Checksum
                        : (item.CloudMd5Checksum ?? string.Empty);

                    var (targetPath, alreadyIdenticalAtTarget, resolvedMd5) = await ResolveDestinationFilePathAsync(
                        destDirFull,
                        item.FileName,
                        actualLength,
                        expectedMd5,
                        activeLocalSource,
                        cancellationToken).ConfigureAwait(false);

                    string targetBaseName = Path.GetFileNameWithoutExtension(targetPath);

                    if (alreadyIdenticalAtTarget)
                    {
                        string? existingSrt = await CopyCompanionIfPresentAsync(
                            item.LocalSrtPath,
                            destDirFull,
                            targetBaseName,
                            item.CaptureTimeLocal,
                            cancellationToken).ConfigureAwait(false);

                        string? existingProxy = await CopyCompanionIfPresentAsync(
                            item.LocalProxyPath,
                            destDirFull,
                            targetBaseName,
                            item.CaptureTimeLocal,
                            cancellationToken).ConfigureAwait(false);

                        await CopyAdjacentThumbSidecarIfPresentAsync(
                            activeLocalSource,
                            destDirFull,
                            targetBaseName,
                            item.CaptureTimeLocal,
                            cancellationToken).ConfigureAwait(false);

                        alreadyThereCount++;
                        completedBatchBytes += itemExpectedSize;
                        progress?.Report(new CopyProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: false,
                            StageMessage: LocalizationService.Instance["CopySvcIdenticalAtDest"],
                            ItemBytesProcessed: actualLength,
                            ItemTotalBytes: actualLength,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        outcomes.Add(new CopiedItemOutcome(
                            item,
                            CopyItemSourceKind.AlreadyInDestination,
                            targetPath,
                            existingSrt,
                            existingProxy,
                            resolvedMd5,
                            0));
                        continue;
                    }

                    progress?.Report(new CopyProgressReport(
                        displayIndex,
                        totalCount,
                        item.FileName,
                        IsCloudDownload: false,
                        StageMessage: LocalizationService.Instance["CopySvcCopyingLocal"],
                        ItemBytesProcessed: 0,
                        ItemTotalBytes: actualLength,
                        BatchBytesProcessed: completedBatchBytes,
                        BatchTotalBytes: batchTotalBytes,
                        SpeedBytesPerSec: 0));

                    string tempCopyPart = Path.Combine(destDirFull, $".skyvault_cp_{Guid.NewGuid():N}.part");
                    long baseBatch = completedBatchBytes;
                    string finalMd5 = await CopyFileToTempWithMd5AndProgressAsync(
                        activeLocalSource,
                        tempCopyPart,
                        expectedMd5,
                        p => progress?.Report(new CopyProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: false,
                            StageMessage: LocalizationService.Instance["CopySvcCopyingFile"],
                            ItemBytesProcessed: p.BytesCopied,
                            ItemTotalBytes: p.TotalBytes,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, baseBatch + p.BytesCopied),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: p.SpeedBytesPerSec)),
                        cancellationToken).ConfigureAwait(false);

                    PreserveCaptureTimestampsSafe(tempCopyPart, item.CaptureTimeLocal);
                    File.Move(tempCopyPart, targetPath);

                    string? finalSrt = await CopyCompanionIfPresentAsync(
                        item.LocalSrtPath,
                        destDirFull,
                        targetBaseName,
                        item.CaptureTimeLocal,
                        cancellationToken).ConfigureAwait(false);

                    string? finalProxy = await CopyCompanionIfPresentAsync(
                        item.LocalProxyPath,
                        destDirFull,
                        targetBaseName,
                        item.CaptureTimeLocal,
                        cancellationToken).ConfigureAwait(false);

                    await CopyAdjacentThumbSidecarIfPresentAsync(
                        activeLocalSource,
                        destDirFull,
                        targetBaseName,
                        item.CaptureTimeLocal,
                        cancellationToken).ConfigureAwait(false);

                    copiedLocalCount++;
                    completedBatchBytes += itemExpectedSize;
                    outcomes.Add(new CopiedItemOutcome(
                        item,
                        CopyItemSourceKind.LocalCopy,
                        targetPath,
                        finalSrt,
                        finalProxy,
                        finalMd5,
                        actualLength));
                }
                else if (!string.IsNullOrWhiteSpace(item.CloudFileId))
                {
                    // Cloud-Only item: Download from Google Drive to temp .part file and place into destination!
                    var account = accountResolver(item)
                                  ?? throw new InvalidOperationException(
                                      LocalizationService.Instance.Format("CopySvcAccountMissingFormat", item.FileName));

                    string expectedCloudMd5 = !string.IsNullOrWhiteSpace(item.CloudMd5Checksum)
                        ? item.CloudMd5Checksum!
                        : (item.Md5Checksum ?? string.Empty);

                    var (targetPath, alreadyIdenticalAtTarget, resolvedMd5) = await ResolveDestinationFilePathAsync(
                        destDirFull,
                        item.FileName,
                        item.SizeBytes,
                        expectedCloudMd5,
                        localSourceForMd5Fallback: null,
                        cancellationToken).ConfigureAwait(false);

                    string targetBaseName = Path.GetFileNameWithoutExtension(targetPath);

                    if (alreadyIdenticalAtTarget)
                    {
                        string? existingOrFetchedSrt = await TryPlaceCloudCompanionSrtAsync(
                            item,
                            account,
                            destDirFull,
                            targetBaseName,
                            effectiveSrtFetcher,
                            cancellationToken).ConfigureAwait(false);

                        alreadyThereCount++;
                        completedBatchBytes += itemExpectedSize;
                        progress?.Report(new CopyProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: true,
                            StageMessage: LocalizationService.Instance["CopySvcIdenticalAtDest"],
                            ItemBytesProcessed: itemExpectedSize,
                            ItemTotalBytes: itemExpectedSize,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        outcomes.Add(new CopiedItemOutcome(
                            item,
                            CopyItemSourceKind.AlreadyInDestination,
                            targetPath,
                            existingOrFetchedSrt,
                            FinalProxyPath: null,
                            resolvedMd5,
                            0));
                        continue;
                    }

                    string tempDlPart = Path.Combine(destDirFull, $".skyvault_dl_{Guid.NewGuid():N}.part");
                    long baseBatch = completedBatchBytes;

                    progress?.Report(new CopyProgressReport(
                        displayIndex,
                        totalCount,
                        item.FileName,
                        IsCloudDownload: true,
                        StageMessage: LocalizationService.Instance.Format("CopySvcDownloadingFromDriveFormat", account.Email),
                        ItemBytesProcessed: 0,
                        ItemTotalBytes: itemExpectedSize,
                        BatchBytesProcessed: baseBatch,
                        BatchTotalBytes: batchTotalBytes,
                        SpeedBytesPerSec: 0));

                    try
                    {
                        string downloadedMd5 = await effectiveDownloader(
                            item,
                            account,
                            tempDlPart,
                            dl =>
                            {
                                long effectiveBatchTotal = Math.Max(batchTotalBytes, baseBatch + dl.TotalBytes);
                                progress?.Report(new CopyProgressReport(
                                    displayIndex,
                                    totalCount,
                                    item.FileName,
                                    IsCloudDownload: true,
                                    StageMessage: LocalizationService.Instance.Format("CopySvcDownloadingFromDriveFormat", account.Email),
                                    ItemBytesProcessed: dl.BytesTransferred,
                                    ItemTotalBytes: dl.TotalBytes,
                                    BatchBytesProcessed: Math.Min(effectiveBatchTotal, baseBatch + dl.BytesTransferred),
                                    BatchTotalBytes: effectiveBatchTotal,
                                    SpeedBytesPerSec: dl.SpeedBytesPerSec));
                            },
                            cancellationToken).ConfigureAwait(false);

                        progress?.Report(new CopyProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: true,
                            StageMessage: LocalizationService.Instance["CopySvcSavingDownload"],
                            ItemBytesProcessed: itemExpectedSize,
                            ItemTotalBytes: itemExpectedSize,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, baseBatch + itemExpectedSize),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        PreserveCaptureTimestampsSafe(tempDlPart, item.CaptureTimeLocal);
                        File.Move(tempDlPart, targetPath);

                        string? downloadedSrt = await TryPlaceCloudCompanionSrtAsync(
                            item,
                            account,
                            destDirFull,
                            targetBaseName,
                            effectiveSrtFetcher,
                            cancellationToken).ConfigureAwait(false);

                        long finalLen = new FileInfo(targetPath).Length;
                        downloadedCloudCount++;
                        completedBatchBytes += itemExpectedSize;

                        outcomes.Add(new CopiedItemOutcome(
                            item,
                            CopyItemSourceKind.CloudDownloadAndCopy,
                            targetPath,
                            downloadedSrt,
                            FinalProxyPath: null,
                            downloadedMd5,
                            finalLen));
                    }
                    finally
                    {
                        try { if (File.Exists(tempDlPart)) File.Delete(tempDlPart); } catch { }
                    }
                }
                else
                {
                    errors.Add((item.FileName, LocalizationService.Instance["CopySvcNoSourceFound"]));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogError("CopyTo", ex.Message, item.FileName, $"Dest={destDirFull}", ex);
                errors.Add((item.FileName, ex.Message));
                completedBatchBytes += itemExpectedSize;
            }
        }

        return new BatchCopyResult(
            destDirFull,
            outcomes,
            copiedLocalCount,
            downloadedCloudCount,
            alreadyThereCount,
            errors);
    }
}
