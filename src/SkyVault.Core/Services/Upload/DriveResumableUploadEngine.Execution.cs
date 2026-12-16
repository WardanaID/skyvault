using System.Diagnostics;
using System.Text.Json;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class DriveResumableUploadEngine
{
    public async Task<CloudFileRecord> ExecuteResumableUploadAsync(
        UploadExecutionInput input,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Func<long> bandwidthLimitBytesProvider,
        Action<TransferProgressSnapshot>? onProgress,
        CancellationToken cancellationToken)
    {
        string activeSourceFile = !string.IsNullOrWhiteSpace(input.StagingPath) && File.Exists(input.StagingPath)
            ? input.StagingPath
            : input.SourcePath;

        if (!File.Exists(activeSourceFile))
        {
            throw new FileNotFoundException(LocalizationService.Instance["EngineSourceFileMissing"], activeSourceFile);
        }

        long totalSize = new FileInfo(activeSourceFile).Length;
        int totalChunks = Math.Max(1, (int)Math.Ceiling(totalSize / (double)BulkSegmentBytes));
        var sw = Stopwatch.StartNew();
        long highWaterBytesSent = 0;

        void ReportStage(TransferStage stage, long rawSent, double speed, double? eta, string detail)
        {
            long monotonicSent = Math.Clamp(Math.Max(Interlocked.Read(ref highWaterBytesSent), rawSent), 0, totalSize);
            Interlocked.Exchange(ref highWaterBytesSent, monotonicSent);

            int curChunk = monotonicSent <= 0 ? 1 : Math.Min(totalChunks, (int)(monotonicSent / BulkSegmentBytes) + 1);
            onProgress?.Invoke(new TransferProgressSnapshot(
                stage,
                monotonicSent,
                totalSize,
                speed,
                eta,
                sw.Elapsed.TotalSeconds,
                curChunk,
                totalChunks,
                detail));
        }

        AppDiagnosticsLogger.LogInfo(
            "Upload",
            $"Memulai proses upload ({UnifiedFootageItem.FormatBytes(totalSize)}) ke {input.TargetAccountEmail} [{input.AuthProvider}]",
            input.FileName);

        ReportStage(TransferStage.ConnectingDrive, 0, 0, null, LocalizationService.Instance["EnginePreparingDestFolder"]);

        DateTime effectiveCaptureLocal = FootageTimestampResolver.IsPlausibleCaptureTime(input.CaptureTimeLocal)
            ? FootageTimestampResolver.NormalizeLocalCaptureTime(input.CaptureTimeLocal)
            : DroneMediaScanner.ExtractCaptureTimeLocal(new FileInfo(activeSourceFile), input.CompanionSrtPath);

        var (yearSeg, dateSessionSeg) = GoogleDriveSyncService.BuildTargetSubfolderSegments(effectiveCaptureLocal, input.SessionLabel);
        string relativeFolderPath = $"{input.TargetRootFolderName}/{yearSeg}/{dateSessionSeg}";

        string rootFolderId = await EnsureRootFolderIdAsync(
            input.TargetAccountId,
            input.TargetRootFolderId,
            input.TargetRootFolderName,
            input.FileName,
            accessTokenProvider,
            note => ReportStage(TransferStage.ConnectingDrive, 0, 0, null, note),
            cancellationToken).ConfigureAwait(false);

        string yearFolderId = await EnsureChildFolderIdAsync(
            input.TargetAccountId,
            rootFolderId,
            yearSeg,
            input.FileName,
            accessTokenProvider,
            note => ReportStage(TransferStage.ConnectingDrive, 0, 0, null, note),
            cancellationToken).ConfigureAwait(false);

        string targetFolderId = await EnsureChildFolderIdAsync(
            input.TargetAccountId,
            yearFolderId,
            dateSessionSeg,
            input.FileName,
            accessTokenProvider,
            note => ReportStage(TransferStage.ConnectingDrive, 0, 0, null, note),
            cancellationToken).ConfigureAwait(false);

        string? sessionUri = input.ResumableSessionUri;
        long resumeOffset = 0;
        JsonElement uploadedFileJson = default;
        bool gotFinalMetadata = false;

        if (!string.IsNullOrWhiteSpace(sessionUri))
        {
            var (queriedOffset, completedJson) = await TryQuerySessionStateAsync(sessionUri, totalSize, accessTokenProvider, cancellationToken).ConfigureAwait(false);
            if (completedJson.ValueKind == JsonValueKind.Object)
            {
                uploadedFileJson = completedJson;
                gotFinalMetadata = true;
                resumeOffset = totalSize;
            }
            else if (queriedOffset.HasValue && queriedOffset.Value >= 0 && queriedOffset.Value <= totalSize)
            {
                resumeOffset = queriedOffset.Value;
                AppDiagnosticsLogger.LogInfo(
                    "Upload",
                    $"Melanjutkan sesi resumable dari offset {UnifiedFootageItem.FormatBytes(resumeOffset)}",
                    input.FileName);
            }
            else
            {
                sessionUri = null;
            }
        }

        if (string.IsNullOrWhiteSpace(sessionUri) && !gotFinalMetadata)
        {
            ReportStage(TransferStage.ConnectingDrive, 0, 0, null, LocalizationService.Instance["EngineOpeningResumable"]);
            var initialLabelProps = FootageLabelEngine.EncodeInitialDrivePropertiesForCreate(
                input.InitialIsFavorite,
                input.InitialTags,
                input.InitialLabelsUpdatedUtc);
            sessionUri = await InitiateResumableSessionAsync(
                input.FileName,
                GetMimeTypeForExtension(Path.GetExtension(input.FileName)),
                targetFolderId,
                totalSize,
                effectiveCaptureLocal,
                initialLabelProps,
                accessTokenProvider,
                note => ReportStage(TransferStage.ConnectingDrive, 0, 0, null, note),
                cancellationToken).ConfigureAwait(false);
            resumeOffset = 0;
        }

        Interlocked.Exchange(ref highWaterBytesSent, resumeOffset);

        await _database.UpdateUploadJobStateByIdAsync(
            input.JobId,
            totalSize,
            resumeOffset,
            input.Md5Checksum,
            sessionUri,
            FootageSyncStatus.Uploading,
            null).ConfigureAwait(false);

        var throughputTracker = new SlidingThroughputTracker();
        long currentBytesSent = resumeOffset;
        double currentSpeed = 0;
        int isInFinalCommitTail = 0;
        string activeTailDetail = LocalizationService.Instance["EngineFinalCommitTail"];

        if (!gotFinalMetadata)
        {
            ReportStage(
                TransferStage.UploadingStream,
                currentBytesSent,
                0,
                null,
                resumeOffset > 0
                    ? LocalizationService.Instance.Format("EngineResumingFromOffsetFormat", UnifiedFootageItem.FormatBytes(resumeOffset))
                    : LocalizationService.Instance["EngineStreamingData"]);

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            int inStreamPhase = 1;
            Task heartbeatTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
                try
                {
                    while (await timer.WaitForNextTickAsync(heartbeatCts.Token).ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref inStreamPhase) == 0) break;
                        long sentNow = Interlocked.Read(ref currentBytesSent);
                        double spdNow = throughputTracker.GetCurrentSpeedBytesPerSec();
                        Volatile.Write(ref currentSpeed, spdNow);
                        bool committingTail = Volatile.Read(ref isInFinalCommitTail) == 1;
                        double? etaSec = committingTail ? 0 : ComputeEtaSeconds(totalSize - sentNow, spdNow);
                        ReportStage(
                            committingTail ? TransferStage.VerifyingServerMd5 : TransferStage.UploadingStream,
                            sentNow,
                            spdNow,
                            etaSec,
                            committingTail ? Volatile.Read(ref activeTailDetail) : string.Empty);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);

            try
            {
                await using var fs = new FileStream(
                    activeSourceFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    SocketFrameBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                long position = resumeOffset;
                while (position < totalSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var (segmentLength, isFinalTail) = ComputeNextSegmentPlan(position, totalSize);
                    long segmentStart = position;
                    long segmentEndInclusive = segmentStart + segmentLength - 1;

                    bool tailModeActive = isFinalTail && totalSize > ResumableBlockUnitBytes;
                    Volatile.Write(ref isInFinalCommitTail, tailModeActive ? 1 : 0);

                    if (tailModeActive)
                    {
                        Volatile.Write(ref activeTailDetail, LocalizationService.Instance["EngineFinalCommitTail"]);
                        ReportStage(
                            TransferStage.VerifyingServerMd5,
                            segmentStart,
                            Volatile.Read(ref currentSpeed),
                            0,
                            Volatile.Read(ref activeTailDetail));
                    }

                    var respResult = await SendResumableSegmentWithRetryAsync(
                        fs,
                        input.FileName,
                        sessionUri!,
                        segmentStart,
                        segmentLength,
                        segmentEndInclusive,
                        totalSize,
                        isFinalTail,
                        accessTokenProvider,
                        bandwidthLimitBytesProvider,
                        bytesInSegment =>
                        {
                            long absoluteSent = segmentStart + bytesInSegment;
                            Interlocked.Exchange(ref currentBytesSent, absoluteSent);
                            throughputTracker.RecordAbsoluteBytes(absoluteSent);
                            double spd = throughputTracker.GetCurrentSpeedBytesPerSec();
                            Volatile.Write(ref currentSpeed, spd);
                            bool tailMode = Volatile.Read(ref isInFinalCommitTail) == 1;
                            double? eta = tailMode ? 0 : ComputeEtaSeconds(totalSize - absoluteSent, spd);
                            ReportStage(
                                tailMode ? TransferStage.VerifyingServerMd5 : TransferStage.UploadingStream,
                                absoluteSent,
                                spd,
                                eta,
                                tailMode ? Volatile.Read(ref activeTailDetail) : string.Empty);
                        },
                        retryNote =>
                        {
                            if (Volatile.Read(ref isInFinalCommitTail) == 1)
                            {
                                Volatile.Write(ref activeTailDetail, retryNote);
                            }
                            long sentNow = Interlocked.Read(ref currentBytesSent);
                            bool tailMode = Volatile.Read(ref isInFinalCommitTail) == 1;
                            ReportStage(
                                tailMode ? TransferStage.VerifyingServerMd5 : TransferStage.UploadingStream,
                                sentNow,
                                Volatile.Read(ref currentSpeed),
                                null,
                                retryNote);
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (respResult.IsCompleted)
                    {
                        uploadedFileJson = respResult.CompletedMetadata;
                        gotFinalMetadata = true;
                        position = totalSize;
                        Interlocked.Exchange(ref currentBytesSent, totalSize);
                        double finalSpd = Math.Max(Volatile.Read(ref currentSpeed), throughputTracker.GetCurrentSpeedBytesPerSec());
                        ReportStage(TransferStage.VerifyingServerMd5, totalSize, finalSpd, 0, LocalizationService.Instance["EngineVerifyingServerMd5"]);
                        break;
                    }

                    position = respResult.NextOffset;
                    Interlocked.Exchange(ref currentBytesSent, position);

                    await _database.UpdateUploadJobStateByIdAsync(
                        input.JobId,
                        totalSize,
                        position,
                        input.Md5Checksum,
                        sessionUri,
                        FootageSyncStatus.Uploading,
                        null).ConfigureAwait(false);
                }
            }
            finally
            {
                Volatile.Write(ref inStreamPhase, 0);
                heartbeatCts.Cancel();
                try { await heartbeatTask.ConfigureAwait(false); } catch { }
            }
        }

        string driveFileId = string.Empty;
        string driveMd5 = string.Empty;
        string? webLink = null;

        if (gotFinalMetadata && uploadedFileJson.ValueKind == JsonValueKind.Object)
        {
            driveFileId = uploadedFileJson.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
            driveMd5 = uploadedFileJson.TryGetProperty("md5Checksum", out var mEl) ? (mEl.GetString() ?? string.Empty).ToLowerInvariant() : string.Empty;
            webLink = uploadedFileJson.TryGetProperty("webViewLink", out var wEl) ? wEl.GetString() : null;
        }

        ReportStage(TransferStage.VerifyingServerMd5, totalSize, Volatile.Read(ref currentSpeed), 0, LocalizationService.Instance["EngineVerifyingServerMd5"]);

        if (string.IsNullOrWhiteSpace(driveMd5) && !string.IsNullOrWhiteSpace(driveFileId))
        {
            var fetched = await FetchFileMetadataByIdAsync(driveFileId, input.FileName, accessTokenProvider, cancellationToken).ConfigureAwait(false);
            if (fetched.HasValue)
            {
                if (string.IsNullOrWhiteSpace(driveMd5)) driveMd5 = fetched.Value.Md5;
                webLink ??= fetched.Value.WebViewLink;
            }
        }

        if (!string.IsNullOrWhiteSpace(input.Md5Checksum) &&
            !string.IsNullOrWhiteSpace(driveMd5) &&
            !string.Equals(input.Md5Checksum, driveMd5, StringComparison.OrdinalIgnoreCase))
        {
            string mismatchMsg = LocalizationService.Instance.Format("EngineMd5MismatchFormat", input.Md5Checksum, driveMd5);
            AppDiagnosticsLogger.LogError("Upload", mismatchMsg, input.FileName);
            throw new InvalidDataException(mismatchMsg);
        }

        bool uploadedSrt = false;
        if (!string.IsNullOrWhiteSpace(input.CompanionSrtPath) && File.Exists(input.CompanionSrtPath))
        {
            ReportStage(TransferStage.UploadingCompanionSrt, totalSize, Volatile.Read(ref currentSpeed), 0, LocalizationService.Instance["EngineUploadingSrt"]);
            uploadedSrt = await TryUploadSmallSidecarMultipartAsync(
                input.CompanionSrtPath,
                targetFolderId,
                effectiveCaptureLocal,
                accessTokenProvider,
                cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(driveFileId))
        {
            driveFileId = $"localfallback:{Guid.NewGuid():N}";
        }

        webLink ??= CloudStreamService.IsRealGoogleDriveFileId(driveFileId)
            ? $"https://drive.google.com/file/d/{driveFileId}/view"
            : null;

        var cloudRecord = new CloudFileRecord
        {
            DriveFileId = driveFileId,
            AccountId = input.TargetAccountId,
            AccountEmail = input.TargetAccountEmail,
            Name = input.FileName,
            RelativeFolderPath = relativeFolderPath,
            MimeType = GetMimeTypeForExtension(Path.GetExtension(input.FileName)),
            SizeBytes = totalSize,
            Md5Checksum = !string.IsNullOrWhiteSpace(driveMd5) ? driveMd5 : input.Md5Checksum.ToLowerInvariant(),
            CaptureTimeUtc = effectiveCaptureLocal.ToUniversalTime(),
            WebViewLink = webLink,
            HasCompanionSrt = uploadedSrt,
            IsTrashed = false
        };

        await _database.UpsertCloudFileAsync(cloudRecord).ConfigureAwait(false);

        FootageSyncStatus finalStatus = !string.IsNullOrWhiteSpace(input.SourcePath) && File.Exists(input.SourcePath)
            ? FootageSyncStatus.SyncedBoth
            : FootageSyncStatus.CloudOnly;

        await _database.UpdateUploadJobStateByIdAsync(
            input.JobId,
            totalSize,
            totalSize,
            cloudRecord.Md5Checksum,
            null,
            finalStatus,
            null).ConfigureAwait(false);

        AppDiagnosticsLogger.LogInfo(
            "Upload",
            $"Berhasil di-upload & terverifikasi MD5 ({cloudRecord.Md5Checksum}) dalam {sw.Elapsed.TotalSeconds:F1} dtk",
            input.FileName,
            $"DriveFileId={driveFileId}, Folder={relativeFolderPath}, CompanionSrt={uploadedSrt}");

        ReportStage(TransferStage.Completed, totalSize, Volatile.Read(ref currentSpeed), 0, LocalizationService.Instance["StageVerified100"]);
        return cloudRecord;
    }
}
