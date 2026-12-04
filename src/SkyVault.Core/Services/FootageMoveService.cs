using System.Diagnostics;
using System.Security.Cryptography;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public enum MoveItemSourceKind
{
    LocalMove,
    CloudDownloadAndMove,
    AlreadyInDestination
}

public sealed record MoveProgressReport(
    int CurrentIndex,
    int TotalCount,
    string FileName,
    bool IsCloudDownload,
    string StageMessage,
    long ItemBytesProcessed,
    long ItemTotalBytes,
    long BatchBytesProcessed,
    long BatchTotalBytes,
    double SpeedBytesPerSec);

public sealed record MovedItemOutcome(
    UnifiedFootageItem Item,
    MoveItemSourceKind Kind,
    string? PreviousLocalPath,
    string FinalFilePath,
    string? FinalSrtPath,
    string? FinalProxyPath,
    string ComputedMd5,
    long BytesTransferred);

public sealed record BatchMoveResult(
    string DestinationFolder,
    IReadOnlyList<MovedItemOutcome> Outcomes,
    int MovedLocalCount,
    int DownloadedCloudCount,
    int AlreadyThereCount,
    IReadOnlyList<(string FileName, string ErrorMessage)> Errors)
{
    public int SucceededCount => MovedLocalCount + DownloadedCloudCount + AlreadyThereCount;
    public int FailedCount => Errors.Count;
}

public delegate Task<string> CloudFileDownloadDelegate(
    UnifiedFootageItem item,
    GoogleAccountProfile account,
    string tempDestinationPath,
    Action<(long BytesTransferred, long TotalBytes, double SpeedBytesPerSec)> onProgress,
    CancellationToken ct);

public delegate Task<string?> CloudCompanionSrtFetchDelegate(
    UnifiedFootageItem item,
    GoogleAccountProfile account,
    CancellationToken ct);

/// <summary>
/// Safely moves selected local drone footage (along with .SRT / .LRF / .LRV / .THM sidecars) to a target directory,
/// or downloads Cloud-Only footage to a verified temporary file and moves it atomically into the target directory.
/// </summary>
public sealed class FootageMoveService
{
    private readonly CloudStreamService? _cloudStreams;

    public FootageMoveService(CloudStreamService? cloudStreams = null)
    {
        _cloudStreams = cloudStreams;
    }

    public async Task<BatchMoveResult> ExecuteMoveBatchAsync(
        IReadOnlyList<UnifiedFootageItem> items,
        string destinationFolder,
        Func<UnifiedFootageItem, GoogleAccountProfile?> accountResolver,
        Func<string, bool>? isPathActivelyUploading = null,
        IProgress<MoveProgressReport>? progress = null,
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

        var outcomes = new List<MovedItemOutcome>(items.Count);
        var errors = new List<(string FileName, string ErrorMessage)>();
        int movedLocalCount = 0;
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
                    string? previousPrimaryLocal = hasLocalFile ? activeLocalSource : null;
                    var sourceInfo = new FileInfo(activeLocalSource);
                    long actualLength = sourceInfo.Length;
                    if (itemExpectedSize <= 0) itemExpectedSize = actualLength;

                    string? sourceParentDir = Path.GetDirectoryName(activeLocalSource);
                    if (hasLocalFile && PathsEqualNormalized(sourceParentDir, destDirFull))
                    {
                        alreadyThereCount++;
                        completedBatchBytes += itemExpectedSize;
                        progress?.Report(new MoveProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: false,
                            StageMessage: "Sudah berada di direktori tujuan",
                            ItemBytesProcessed: actualLength,
                            ItemTotalBytes: actualLength,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        outcomes.Add(new MovedItemOutcome(
                            item,
                            MoveItemSourceKind.AlreadyInDestination,
                            previousPrimaryLocal,
                            activeLocalSource,
                            item.LocalSrtPath,
                            item.LocalProxyPath,
                            item.Md5Checksum ?? string.Empty,
                            0));
                        continue;
                    }

                    bool preserveSource = hasStagingFallback ||
                                          (isPathActivelyUploading?.Invoke(activeLocalSource) ?? false);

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
                        string? movedSrt = await MoveOrCopyCompanionIfPresentAsync(
                            item.LocalSrtPath,
                            destDirFull,
                            targetBaseName,
                            item.CaptureTimeLocal,
                            deleteSource: !preserveSource,
                            cancellationToken).ConfigureAwait(false);

                        string? movedProxy = await MoveOrCopyCompanionIfPresentAsync(
                            item.LocalProxyPath,
                            destDirFull,
                            targetBaseName,
                            item.CaptureTimeLocal,
                            deleteSource: !preserveSource,
                            cancellationToken).ConfigureAwait(false);

                        await MoveAdjacentThumbSidecarIfPresentAsync(
                            activeLocalSource,
                            destDirFull,
                            targetBaseName,
                            item.CaptureTimeLocal,
                            deleteSource: !preserveSource,
                            cancellationToken).ConfigureAwait(false);

                        if (!preserveSource && File.Exists(activeLocalSource))
                        {
                            File.Delete(activeLocalSource);
                        }

                        movedLocalCount++;
                        completedBatchBytes += itemExpectedSize;
                        progress?.Report(new MoveProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: false,
                            StageMessage: "Dipindahkan ke direktori tujuan",
                            ItemBytesProcessed: actualLength,
                            ItemTotalBytes: actualLength,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        outcomes.Add(new MovedItemOutcome(
                            item,
                            MoveItemSourceKind.LocalMove,
                            previousPrimaryLocal,
                            targetPath,
                            movedSrt,
                            movedProxy,
                            resolvedMd5,
                            0));
                        continue;
                    }

                    progress?.Report(new MoveProgressReport(
                        displayIndex,
                        totalCount,
                        item.FileName,
                        IsCloudDownload: false,
                        StageMessage: "Memindahkan file lokal ke direktori tujuan...",
                        ItemBytesProcessed: 0,
                        ItemTotalBytes: actualLength,
                        BatchBytesProcessed: completedBatchBytes,
                        BatchTotalBytes: batchTotalBytes,
                        SpeedBytesPerSec: 0));

                    string finalMd5;
                    if (!preserveSource && SameVolumeRoot(activeLocalSource, targetPath))
                    {
                        File.Move(activeLocalSource, targetPath);
                        PreserveCaptureTimestampsSafe(targetPath, item.CaptureTimeLocal);
                        finalMd5 = resolvedMd5;

                        progress?.Report(new MoveProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: false,
                            StageMessage: "Dipindahkan ke direktori tujuan",
                            ItemBytesProcessed: actualLength,
                            ItemTotalBytes: actualLength,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes + itemExpectedSize),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));
                    }
                    else
                    {
                        string tempMovePart = Path.Combine(destDirFull, $".skyvault_mv_{Guid.NewGuid():N}.part");
                        long baseBatch = completedBatchBytes;
                        finalMd5 = await CopyFileToTempWithMd5AndProgressAsync(
                            activeLocalSource,
                            tempMovePart,
                            expectedMd5,
                            p => progress?.Report(new MoveProgressReport(
                                displayIndex,
                                totalCount,
                                item.FileName,
                                IsCloudDownload: false,
                                StageMessage: "Memindahkan file ke direktori tujuan...",
                                ItemBytesProcessed: p.BytesCopied,
                                ItemTotalBytes: p.TotalBytes,
                                BatchBytesProcessed: Math.Min(batchTotalBytes, baseBatch + p.BytesCopied),
                                BatchTotalBytes: batchTotalBytes,
                                SpeedBytesPerSec: p.SpeedBytesPerSec)),
                            cancellationToken).ConfigureAwait(false);

                        PreserveCaptureTimestampsSafe(tempMovePart, item.CaptureTimeLocal);
                        File.Move(tempMovePart, targetPath);

                        if (!preserveSource && File.Exists(activeLocalSource))
                        {
                            File.Delete(activeLocalSource);
                        }
                    }

                    string? finalSrt = await MoveOrCopyCompanionIfPresentAsync(
                        item.LocalSrtPath,
                        destDirFull,
                        targetBaseName,
                        item.CaptureTimeLocal,
                        deleteSource: !preserveSource,
                        cancellationToken).ConfigureAwait(false);

                    string? finalProxy = await MoveOrCopyCompanionIfPresentAsync(
                        item.LocalProxyPath,
                        destDirFull,
                        targetBaseName,
                        item.CaptureTimeLocal,
                        deleteSource: !preserveSource,
                        cancellationToken).ConfigureAwait(false);

                    await MoveAdjacentThumbSidecarIfPresentAsync(
                        activeLocalSource,
                        destDirFull,
                        targetBaseName,
                        item.CaptureTimeLocal,
                        deleteSource: !preserveSource,
                        cancellationToken).ConfigureAwait(false);

                    movedLocalCount++;
                    completedBatchBytes += itemExpectedSize;
                    outcomes.Add(new MovedItemOutcome(
                        item,
                        MoveItemSourceKind.LocalMove,
                        previousPrimaryLocal,
                        targetPath,
                        finalSrt,
                        finalProxy,
                        finalMd5,
                        actualLength));
                }
                else if (!string.IsNullOrWhiteSpace(item.CloudFileId))
                {
                    // Cloud-Only item: Download from Google Drive to temp .part file and move into destination!
                    var account = accountResolver(item)
                                  ?? throw new InvalidOperationException(
                                      $"Akun Google Drive untuk '{item.FileName}' tidak ditemukan atau belum terhubung.");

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
                        progress?.Report(new MoveProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: true,
                            StageMessage: "Salinan identik (MD5 cocok) sudah ada di tujuan",
                            ItemBytesProcessed: itemExpectedSize,
                            ItemTotalBytes: itemExpectedSize,
                            BatchBytesProcessed: Math.Min(batchTotalBytes, completedBatchBytes),
                            BatchTotalBytes: batchTotalBytes,
                            SpeedBytesPerSec: 0));

                        outcomes.Add(new MovedItemOutcome(
                            item,
                            MoveItemSourceKind.AlreadyInDestination,
                            PreviousLocalPath: null,
                            targetPath,
                            existingOrFetchedSrt,
                            FinalProxyPath: null,
                            resolvedMd5,
                            0));
                        continue;
                    }

                    string tempDlPart = Path.Combine(destDirFull, $".skyvault_dl_{Guid.NewGuid():N}.part");
                    long baseBatch = completedBatchBytes;

                    progress?.Report(new MoveProgressReport(
                        displayIndex,
                        totalCount,
                        item.FileName,
                        IsCloudDownload: true,
                        StageMessage: $"Mengunduh dari Google Drive ({account.Email})...",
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
                                progress?.Report(new MoveProgressReport(
                                    displayIndex,
                                    totalCount,
                                    item.FileName,
                                    IsCloudDownload: true,
                                    StageMessage: $"Mengunduh dari Google Drive ({account.Email})...",
                                    ItemBytesProcessed: dl.BytesTransferred,
                                    ItemTotalBytes: dl.TotalBytes,
                                    BatchBytesProcessed: Math.Min(effectiveBatchTotal, baseBatch + dl.BytesTransferred),
                                    BatchTotalBytes: effectiveBatchTotal,
                                    SpeedBytesPerSec: dl.SpeedBytesPerSec));
                            },
                            cancellationToken).ConfigureAwait(false);

                        progress?.Report(new MoveProgressReport(
                            displayIndex,
                            totalCount,
                            item.FileName,
                            IsCloudDownload: true,
                            StageMessage: "Memindahkan hasil unduhan ke direktori tujuan...",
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

                        outcomes.Add(new MovedItemOutcome(
                            item,
                            MoveItemSourceKind.CloudDownloadAndMove,
                            PreviousLocalPath: null,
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
                    errors.Add((item.FileName, "Sumber file lokal maupun Google Drive tidak ditemukan."));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogError("MoveTo", ex.Message, item.FileName, $"Dest={destDirFull}", ex);
                errors.Add((item.FileName, ex.Message));
                completedBatchBytes += itemExpectedSize;
            }
        }

        return new BatchMoveResult(
            destDirFull,
            outcomes,
            movedLocalCount,
            downloadedCloudCount,
            alreadyThereCount,
            errors);
    }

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

    private static async Task<(string TargetPath, bool AlreadyIdentical, string ResolvedMd5)> ResolveDestinationFilePathAsync(
        string destDirFull,
        string originalFileName,
        long expectedSizeBytes,
        string expectedMd5,
        string? localSourceForMd5Fallback,
        CancellationToken ct)
    {
        string primaryCandidate = Path.Combine(destDirFull, originalFileName);
        if (!File.Exists(primaryCandidate))
        {
            return (primaryCandidate, false, expectedMd5);
        }

        string effectiveMd5 = expectedMd5;

        // Check if primaryCandidate or any existing numbered candidate already holds the exact byte-for-byte MD5 match
        var existingAtPrimary = new FileInfo(primaryCandidate);
        if (expectedSizeBytes > 0 && existingAtPrimary.Length == expectedSizeBytes)
        {
            if (string.IsNullOrWhiteSpace(effectiveMd5) && !string.IsNullOrWhiteSpace(localSourceForMd5Fallback) && File.Exists(localSourceForMd5Fallback))
            {
                effectiveMd5 = await StreamingHashService.ComputeFileMd5Async(localSourceForMd5Fallback, null, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(effectiveMd5))
            {
                string destMd5 = await StreamingHashService.ComputeFileMd5Async(primaryCandidate, null, ct).ConfigureAwait(false);
                if (string.Equals(destMd5, effectiveMd5, StringComparison.OrdinalIgnoreCase))
                {
                    return (primaryCandidate, true, effectiveMd5);
                }
            }
        }

        string baseName = Path.GetFileNameWithoutExtension(originalFileName);
        string ext = Path.GetExtension(originalFileName);
        for (int counter = 1; counter < 10_000; counter++)
        {
            string numbered = Path.Combine(destDirFull, $"{baseName} ({counter}){ext}");
            if (!File.Exists(numbered))
            {
                return (numbered, false, effectiveMd5);
            }

            var numberedInfo = new FileInfo(numbered);
            if (expectedSizeBytes > 0 && numberedInfo.Length == expectedSizeBytes && !string.IsNullOrWhiteSpace(effectiveMd5))
            {
                string numberedMd5 = await StreamingHashService.ComputeFileMd5Async(numbered, null, ct).ConfigureAwait(false);
                if (string.Equals(numberedMd5, effectiveMd5, StringComparison.OrdinalIgnoreCase))
                {
                    return (numbered, true, effectiveMd5);
                }
            }
        }

        return (Path.Combine(destDirFull, $"{baseName}_{Guid.NewGuid():N}{ext}"), false, effectiveMd5);
    }

    private static async Task<string> CopyFileToTempWithMd5AndProgressAsync(
        string sourcePath,
        string tempDestPath,
        string expectedMd5,
        Action<(long BytesCopied, long TotalBytes, double SpeedBytesPerSec)>? onProgress,
        CancellationToken ct)
    {
        const int BufferSize = 1024 * 1024;
        long total = new FileInfo(sourcePath).Length;
        long copied = 0;
        long lastTick = 0;
        byte[] buffer = new byte[BufferSize];
        var sw = Stopwatch.StartNew();

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var dst = new FileStream(tempDestPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                int read;
                while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    md5.AppendData(buffer, 0, read);
                    copied += read;

                    long now = Environment.TickCount64;
                    if (now - lastTick >= 90 || copied >= total)
                    {
                        lastTick = now;
                        double sec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                        onProgress?.Invoke((copied, total, copied / sec));
                    }
                }

                await dst.FlushAsync(ct).ConfigureAwait(false);
            }

            if (copied != total)
            {
                throw new IOException($"Ukuran penyalinan tidak lengkap ({copied}/{total} byte) untuk {Path.GetFileName(sourcePath)}.");
            }

            string computedMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedMd5) &&
                !string.Equals(computedMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Verifikasi integritas salinan gagal untuk {Path.GetFileName(sourcePath)}.");
            }

            return computedMd5;
        }
        catch
        {
            try { if (File.Exists(tempDestPath)) File.Delete(tempDestPath); } catch { }
            throw;
        }
    }

    private static async Task<string?> MoveOrCopyCompanionIfPresentAsync(
        string? companionSourcePath,
        string destDirFull,
        string targetBaseName,
        DateTime captureTimeLocal,
        bool deleteSource,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(companionSourcePath) || !File.Exists(companionSourcePath))
        {
            return null;
        }

        try
        {
            string srcFull = Path.GetFullPath(companionSourcePath);
            string ext = Path.GetExtension(srcFull);
            string destCompanion = Path.Combine(destDirFull, $"{targetBaseName}{ext}");

            if (string.Equals(srcFull, destCompanion, StringComparison.OrdinalIgnoreCase))
            {
                return destCompanion;
            }

            if (File.Exists(destCompanion))
            {
                if (deleteSource && File.Exists(srcFull))
                {
                    File.Delete(srcFull);
                }
                return destCompanion;
            }

            if (deleteSource && SameVolumeRoot(srcFull, destCompanion))
            {
                File.Move(srcFull, destCompanion);
                PreserveCaptureTimestampsSafe(destCompanion, captureTimeLocal);
                return destCompanion;
            }

            string tempCompanion = Path.Combine(destDirFull, $".skyvault_comp_{Guid.NewGuid():N}.part");
            try
            {
                await using (var src = new FileStream(srcFull, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var dst = new FileStream(tempCompanion, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
                {
                    await src.CopyToAsync(dst, 256 * 1024, ct).ConfigureAwait(false);
                }

                PreserveCaptureTimestampsSafe(tempCompanion, captureTimeLocal);
                File.Move(tempCompanion, destCompanion);

                if (deleteSource && File.Exists(srcFull))
                {
                    File.Delete(srcFull);
                }

                return destCompanion;
            }
            finally
            {
                try { if (File.Exists(tempCompanion)) File.Delete(tempCompanion); } catch { }
            }
        }
        catch
        {
            return companionSourcePath;
        }
    }

    private static Task MoveAdjacentThumbSidecarIfPresentAsync(
        string primarySourcePath,
        string destDirFull,
        string targetBaseName,
        DateTime captureTimeLocal,
        bool deleteSource,
        CancellationToken ct)
    {
        try
        {
            string? srcDir = Path.GetDirectoryName(primarySourcePath);
            if (string.IsNullOrWhiteSpace(srcDir)) return Task.CompletedTask;

            string baseName = Path.GetFileNameWithoutExtension(primarySourcePath);
            string thmCandidate = Path.Combine(srcDir, $"{baseName}.THM");
            if (!File.Exists(thmCandidate))
            {
                thmCandidate = Path.Combine(srcDir, $"{baseName}.thm");
                if (!File.Exists(thmCandidate)) return Task.CompletedTask;
            }

            return MoveOrCopyCompanionIfPresentAsync(thmCandidate, destDirFull, targetBaseName, captureTimeLocal, deleteSource, ct);
        }
        catch
        {
            return Task.CompletedTask;
        }
    }

    private static bool PathsEqualNormalized(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
        string normA = Path.GetFullPath(pathA).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normB = Path.GetFullPath(pathB).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameVolumeRoot(string pathA, string pathB)
    {
        string? rootA = Path.GetPathRoot(Path.GetFullPath(pathA));
        string? rootB = Path.GetPathRoot(Path.GetFullPath(pathB));
        return !string.IsNullOrWhiteSpace(rootA) &&
               string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    private static void PreserveCaptureTimestampsSafe(string filePath, DateTime captureTimeLocal)
    {
        if (!FootageTimestampResolver.IsPlausibleCaptureTime(captureTimeLocal)) return;
        try
        {
            DateTime utc = FootageTimestampResolver.NormalizeUtcCaptureTime(captureTimeLocal);
            File.SetCreationTimeUtc(filePath, utc);
            File.SetLastWriteTimeUtc(filePath, utc);
        }
        catch
        {
            // Non-fatal if target filesystem blocks timestamp updates
        }
    }
}
