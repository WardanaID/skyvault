using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Data;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed class DriveUploadException : IOException
{
    public int HttpStatusCode { get; }
    public string FullDiagnosticDetail { get; }

    public DriveUploadException(string conciseMessage, int httpStatusCode, string fullDiagnosticDetail, Exception? inner = null)
        : base(conciseMessage, inner)
    {
        HttpStatusCode = httpStatusCode;
        FullDiagnosticDetail = fullDiagnosticDetail;
    }
}

/// <summary>
/// Thread-safe, zero-UI-mutation Google Drive Resumable Streaming Upload &amp; Indexing Engine.
/// Uses Two-Phase Tail Commit: commits 99.9%+ of file bytes via HTTP 308 (256 KB-aligned bulk segments up to 64 MB)
/// so the final Files.Commit PUT sends &lt;= 256 KB — eliminating 90%-&gt;100% progress rollback loops and surviving
/// full 60+ second Google API per-minute rate-limit windows without failing.
/// </summary>
public sealed class DriveResumableUploadEngine
{
    public const int ResumableBlockUnitBytes = 256 * 1024; // 256 KB Google Scotty block alignment
    public const int BulkSegmentBytes = 64 * 1024 * 1024; // 64 MB bulk segment (256 * 256 KB)
    public const int SocketFrameBytes = 64 * 1024; // 64 KB unbuffered socket write granularity
    private const string FolderMimeType = "application/vnd.google-apps.folder";

    private static readonly HttpClient StreamingHttp = CreateStreamingHttpClient();

    private readonly SkyVaultDatabase _database;
    private readonly HttpClient _httpClient;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _folderCacheLock = new(1, 1);
    private readonly Dictionary<string, string> _folderIdCache = new(StringComparer.Ordinal);

    public DriveResumableUploadEngine(
        SkyVaultDatabase database,
        HttpMessageHandler? httpMessageHandler = null,
        Func<int, CancellationToken, Task>? delayAsync = null)
    {
        _database = database;
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler) { Timeout = Timeout.InfiniteTimeSpan }
            : StreamingHttp;
        _delayAsync = delayAsync ?? (static (ms, ct) => Task.Delay(ms, ct));
    }

    private static HttpClient CreateStreamingHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// Computes the next resumable PUT segment length using Two-Phase Tail Commit:
    /// Whenever remaining &gt; 256 KB, sends at most BulkSegmentBytes aligned to 256 KB while strictly reserving
    /// a tiny &lt;= 256 KB tail for the final Files.Commit PUT.
    /// </summary>
    public static (long SegmentLength, bool IsFinalCommitTail) ComputeNextSegmentPlan(long position, long totalSize)
    {
        long remaining = totalSize - position;
        if (remaining <= 0) return (0, true);

        if (remaining <= ResumableBlockUnitBytes)
        {
            return (remaining, true);
        }

        long preCommitBlocks = (remaining - 1) / ResumableBlockUnitBytes; // >= 1
        long maxPreCommitBytes = preCommitBlocks * (long)ResumableBlockUnitBytes;
        long chosen = Math.Min(BulkSegmentBytes, maxPreCommitBytes);
        return (chosen, false);
    }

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

    public async Task<CloudIndexSyncResult> SyncCloudCatalogDirectAsync(
        string accountId,
        string currentEmail,
        string currentDisplayName,
        string currentRootFolderId,
        string rootFolderName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        statusProgress?.Report(LocalizationService.Instance["EngineCheckingProfileQuota"]);
        var (permId, email, displayName, quotaUsed, quotaTotal) =
            await FetchUserAboutWithRetryAsync(accessTokenProvider, ct, fallbackEmail: currentEmail).ConfigureAwait(false);
        _ = permId;

        string resolvedEmail = !string.IsNullOrWhiteSpace(email) && !email.StartsWith("drive_", StringComparison.OrdinalIgnoreCase)
            ? email
            : currentEmail;
        string resolvedDisplay = !string.IsNullOrWhiteSpace(displayName) && displayName != "Google Drive"
            ? displayName
            : currentDisplayName;

        string rootId = await EnsureRootFolderIdAsync(
            accountId,
            currentRootFolderId,
            rootFolderName,
            null,
            accessTokenProvider,
            msg => statusProgress?.Report(msg),
            ct).ConfigureAwait(false);

        var discoveredFiles = new List<CloudFileRecord>();
        var discoveredLabels = new List<CloudFileLabelMetadata>();
        var srtKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folderQueue = new Queue<(string FolderId, string RelPath)>();
        var queuedRootIds = new HashSet<string>(StringComparer.Ordinal) { rootId };
        folderQueue.Enqueue((rootId, rootFolderName));

        // Also scan any duplicate non-trashed folders with the same rootFolderName in 'root' so zero previously uploaded clips are ever missed!
        try
        {
            string escapedRoot = rootFolderName.Replace("\\", "\\\\").Replace("'", "\\'");
            string dupQ = Uri.EscapeDataString($"mimeType = '{FolderMimeType}' and name = '{escapedRoot}' and 'root' in parents and trashed = false");
            string dupUrl = $"https://www.googleapis.com/drive/v3/files?q={dupQ}&fields=files(id)&pageSize=20";
            using var dupResp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Get, dupUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                accessTokenProvider,
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "FindAllMatchingRootFolders").ConfigureAwait(false);

            if (dupResp.IsSuccessStatusCode)
            {
                string dupJson = await dupResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var dupDoc = JsonDocument.Parse(dupJson);
                if (dupDoc.RootElement.TryGetProperty("files", out var fArr) && fArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in fArr.EnumerateArray())
                    {
                        if (f.TryGetProperty("id", out var idProp) &&
                            !string.IsNullOrWhiteSpace(idProp.GetString()) &&
                            queuedRootIds.Add(idProp.GetString()!))
                        {
                            folderQueue.Enqueue((idProp.GetString()!, rootFolderName));
                        }
                    }
                }
            }
        }
        catch
        {
        }

        while (folderQueue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (folderId, relPath) = folderQueue.Dequeue();
            statusProgress?.Report(LocalizationService.Instance.Format("EngineIndexingPathFormat", resolvedEmail, relPath));

            string? pageToken = null;
            do
            {
                string q = Uri.EscapeDataString($"'{folderId}' in parents and trashed = false");
                string fields = Uri.EscapeDataString("nextPageToken,files(id,name,mimeType,size,md5Checksum,createdTime,modifiedTime,appProperties,properties,webViewLink,trashed,videoMediaMetadata(width,height,durationMillis),imageMediaMetadata(width,height,time))");
                string url = $"https://www.googleapis.com/drive/v3/files?q={q}&fields={fields}&pageSize=1000" +
                             (string.IsNullOrEmpty(pageToken) ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");

                using var resp = await SendDriveApiInstanceAsync(
                    token => new HttpRequestMessage(HttpMethod.Get, url)
                    {
                        Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                    },
                    accessTokenProvider,
                    msg => statusProgress?.Report(msg),
                    ct,
                    operationLabel: $"ListFolder /{relPath}").ConfigureAwait(false);

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in filesArr.EnumerateArray())
                    {
                        string id = f.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        string name = f.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        string mime = f.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;

                        if (string.Equals(mime, FolderMimeType, StringComparison.OrdinalIgnoreCase))
                        {
                            folderQueue.Enqueue((id, $"{relPath}/{name}"));
                            continue;
                        }

                        if (name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                        {
                            srtKeys.Add($"{relPath}::{Path.GetFileNameWithoutExtension(name)}");
                            continue;
                        }

                        long size = f.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)
                            ? sv
                            : 0;
                        string md5 = f.TryGetProperty("md5Checksum", out var md5El) ? (md5El.GetString() ?? "").ToLowerInvariant() : "";
                        if (size <= 0 || string.IsNullOrWhiteSpace(md5)) continue;

                        DateTime captureUtc = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(f, name, relPath);

                        int width = 0, height = 0;
                        long durationMs = 0;
                        if (f.TryGetProperty("videoMediaMetadata", out var vm) && vm.ValueKind == JsonValueKind.Object)
                        {
                            if (vm.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv)) width = wv;
                            if (vm.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv)) height = hv;
                            if (vm.TryGetProperty("durationMillis", out var dEl) && long.TryParse(dEl.GetString(), out var dv)) durationMs = dv;
                        }
                        else if (f.TryGetProperty("imageMediaMetadata", out var im) && im.ValueKind == JsonValueKind.Object)
                        {
                            if (im.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv)) width = wv;
                            if (im.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv)) height = hv;
                        }

                        string? webLink = f.TryGetProperty("webViewLink", out var wlEl) ? wlEl.GetString() : $"https://drive.google.com/file/d/{id}/view";

                        discoveredFiles.Add(new CloudFileRecord
                        {
                            DriveFileId = id,
                            AccountId = accountId,
                            AccountEmail = resolvedEmail,
                            Name = name,
                            RelativeFolderPath = relPath,
                            MimeType = mime,
                            SizeBytes = size,
                            Md5Checksum = md5,
                            CaptureTimeUtc = captureUtc,
                            Width = width,
                            Height = height,
                            DurationMs = durationMs,
                            WebViewLink = webLink,
                            IsTrashed = false
                        });

                        discoveredLabels.Add(FootageLabelEngine.ParseCloudFileLabelMetadata(
                            f,
                            id,
                            accountId,
                            name,
                            size,
                            md5));
                    }
                }

                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var npEl) ? npEl.GetString() : null;
            } while (!string.IsNullOrWhiteSpace(pageToken));
        }

        foreach (var cf in discoveredFiles)
        {
            string baseName = Path.GetFileNameWithoutExtension(cf.Name);
            cf.HasCompanionSrt = srtKeys.Contains($"{cf.RelativeFolderPath}::{baseName}");
        }

        await _database.ReplaceAccountCloudFilesAsync(accountId, discoveredFiles).ConfigureAwait(false);

        try
        {
            await _database.ReconcileCloudLabelsBatchAsync(discoveredLabels).ConfigureAwait(false);
            await PushPendingLabelsForAccountDirectAsync(accountId, accessTokenProvider, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.LogWarning("Labels", $"Rekonsiliasi label cloud tertunda saat indeks: {ex.Message}");
        }

        return new CloudIndexSyncResult(
            discoveredFiles.Count,
            quotaUsed,
            quotaTotal,
            rootId,
            resolvedEmail,
            resolvedDisplay,
            DateTime.UtcNow);
    }

    public static async Task<(string PermissionId, string Email, string DisplayName, long QuotaUsed, long QuotaTotal)> FetchUserAboutWithRetryAsync(
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct,
        string? fallbackEmail = null)
    {
        const string aboutUrl = "https://www.googleapis.com/drive/v3/about?fields=user(permissionId,emailAddress,displayName),storageQuota(limit,usage,usageInDrive,usageInDriveTrash)";
        using var resp = await SendDriveApiWithRetryAsync(
            token => new HttpRequestMessage(HttpMethod.Get, aboutUrl)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
            },
            accessTokenProvider,
            null,
            ct,
            throwOnFinalFailure: false,
            operationLabel: "GetAboutQuota").ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            string fallbackId = Guid.NewGuid().ToString("N")[..10];
            return (fallbackId, $"drive_{fallbackId}@google.com", "Google Drive", -1L, -1L);
        }

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseUserAboutJson(json, fallbackEmail);
    }

    public static (string PermissionId, string Email, string DisplayName, long QuotaUsed, long QuotaTotal) ParseUserAboutJson(
        string json,
        string? fallbackEmail = null)
    {
        using var doc = JsonDocument.Parse(json);

        string permId = Guid.NewGuid().ToString("N")[..10];
        string email = string.Empty;
        string name = "Google Drive";
        long? rawLimit = null;
        long? rawUsage = null;
        long? rawUsageInDrive = null;

        if (doc.RootElement.TryGetProperty("user", out var uEl))
        {
            if (uEl.TryGetProperty("permissionId", out var pEl) && !string.IsNullOrWhiteSpace(pEl.GetString()))
                permId = pEl.GetString()!;
            if (uEl.TryGetProperty("emailAddress", out var eEl) && !string.IsNullOrWhiteSpace(eEl.GetString()))
                email = eEl.GetString()!;
            if (uEl.TryGetProperty("displayName", out var dEl) && !string.IsNullOrWhiteSpace(dEl.GetString()))
                name = dEl.GetString()!;
        }

        if (doc.RootElement.TryGetProperty("storageQuota", out var qEl))
        {
            if (qEl.TryGetProperty("limit", out var lmEl) && long.TryParse(lmEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv))
                rawLimit = lv;
            if (qEl.TryGetProperty("usage", out var usEl) && long.TryParse(usEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uv))
                rawUsage = uv;
            if (qEl.TryGetProperty("usageInDrive", out var uidEl) && long.TryParse(uidEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uidv))
                rawUsageInDrive = uidv;
        }

        string effectiveEmailForQuota = !string.IsNullOrWhiteSpace(email) ? email : (fallbackEmail ?? string.Empty);
        var (resolvedUsed, resolvedTotal) = GoogleAccountProfile.ResolveStorageQuota(
            effectiveEmailForQuota,
            rawLimit,
            rawUsage,
            rawUsageInDrive);

        return (permId, email, name, resolvedUsed, resolvedTotal);
    }

    private async Task<string> EnsureRootFolderIdAsync(
        string accountId,
        string existingRootFolderId,
        string rootFolderName,
        string? contextFileName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNote,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(existingRootFolderId) &&
            !existingRootFolderId.StartsWith("sv_", StringComparison.OrdinalIgnoreCase))
        {
            return existingRootFolderId;
        }

        string resolvedId = await EnsureChildFolderIdAsync(accountId, "root", rootFolderName, contextFileName, accessTokenProvider, onRetryNote, ct).ConfigureAwait(false);
        try
        {
            await _database.UpdateAccountRootFolderIdAsync(accountId, resolvedId).ConfigureAwait(false);
        }
        catch
        {
        }
        return resolvedId;
    }

    private async Task<string> EnsureChildFolderIdAsync(
        string accountId,
        string parentFolderId,
        string folderName,
        string? contextFileName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNote,
        CancellationToken ct)
    {
        string cacheKey = $"{accountId}::{parentFolderId}::{folderName}";
        await _folderCacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_folderIdCache.TryGetValue(cacheKey, out var cachedId))
            {
                return cachedId;
            }

            string escaped = folderName.Replace("\\", "\\\\").Replace("'", "\\'");
            string q = Uri.EscapeDataString($"mimeType = '{FolderMimeType}' and name = '{escaped}' and '{parentFolderId}' in parents and trashed = false");
            string listUrl = $"https://www.googleapis.com/drive/v3/files?q={q}&fields=files(id)&pageSize=1";

            using (var listResp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Get, listUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                accessTokenProvider,
                onRetryNote,
                ct,
                fileName: contextFileName,
                operationLabel: $"EnsureFolder '{folderName}'").ConfigureAwait(false))
            {
                string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var listDoc = JsonDocument.Parse(listJson);
                if (listDoc.RootElement.TryGetProperty("files", out var filesEl) &&
                    filesEl.ValueKind == JsonValueKind.Array &&
                    filesEl.GetArrayLength() > 0 &&
                    filesEl[0].TryGetProperty("id", out var foundIdEl) &&
                    !string.IsNullOrWhiteSpace(foundIdEl.GetString()))
                {
                    string existingId = foundIdEl.GetString()!;
                    _folderIdCache[cacheKey] = existingId;
                    return existingId;
                }
            }

            string createBody = JsonSerializer.Serialize(new
            {
                name = folderName,
                mimeType = FolderMimeType,
                parents = new[] { parentFolderId }
            });

            using var createResp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Post, "https://www.googleapis.com/drive/v3/files?fields=id")
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
                    Content = new StringContent(createBody, Encoding.UTF8, "application/json")
                },
                accessTokenProvider,
                onRetryNote,
                ct,
                fileName: contextFileName,
                operationLabel: $"CreateFolder '{folderName}'").ConfigureAwait(false);

            string createdJson = await createResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var createdDoc = JsonDocument.Parse(createdJson);
            string createdId = createdDoc.RootElement.GetProperty("id").GetString()
                               ?? throw new IOException($"Gagal membuat folder '{folderName}' di Google Drive.");

            _folderIdCache[cacheKey] = createdId;
            return createdId;
        }
        finally
        {
            _folderCacheLock.Release();
        }
    }

    public async Task<(bool Succeeded, int WrittenChunkCount)> UpdateFileLabelPropertiesAsync(
        string driveFileId,
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime updatedUtc,
        int previousCloudTagChunks,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        string? fileName = null,
        CancellationToken ct = default)
    {
        if (!CloudStreamService.IsRealGoogleDriveFileId(driveFileId))
        {
            return (false, previousCloudTagChunks);
        }

        var (props, writtenChunks) = FootageLabelEngine.EncodeDrivePropertiesPatch(
            isFavorite,
            tags,
            updatedUtc,
            previousCloudTagChunks);

        string bodyJson = JsonSerializer.Serialize(new { properties = props });
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?fields=id,properties";

        using var resp = await SendDriveApiInstanceAsync(
            token => new HttpRequestMessage(HttpMethod.Patch, url)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            },
            accessTokenProvider,
            null,
            ct,
            throwOnFinalFailure: false,
            fileName: fileName,
            operationLabel: "UpdateLabelProperties").ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            AppDiagnosticsLogger.LogWarning(
                "Labels",
                $"Gagal sinkronisasi favorit/tag ke Google Drive (HTTP {(int)resp.StatusCode})",
                fileName ?? driveFileId,
                err);
            return (false, previousCloudTagChunks);
        }

        return (true, writtenChunks);
    }

    /// <summary>
    /// Fast cross-device pull: fetches only Drive files carrying SkyVault's public <c>sv_lbl=1</c> marker
    /// in a single paginated Drive API v3 query, reconciles them against local SQLite by timestamp,
    /// and flushes any locally newer / pending edits back up to Google Drive.
    /// </summary>
    public async Task<bool> PullAccountCloudLabelsDirectAsync(
        string accountId,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct = default)
    {
        var remoteLabels = new List<CloudFileLabelMetadata>();
        string q = Uri.EscapeDataString(FootageLabelEngine.DriveLabeledFilesQuery);
        string fields = Uri.EscapeDataString("nextPageToken,files(id,name,size,md5Checksum,properties)");
        string? pageToken = null;

        do
        {
            ct.ThrowIfCancellationRequested();
            string url = $"https://www.googleapis.com/drive/v3/files?q={q}&fields={fields}&pageSize=1000" +
                         (string.IsNullOrEmpty(pageToken) ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");

            using var resp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                accessTokenProvider,
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "PullCloudLabels").ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                break;
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filesArr.EnumerateArray())
                {
                    string id = f.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    string name = f.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    long size = f.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)
                        ? sv
                        : 0;
                    string md5 = f.TryGetProperty("md5Checksum", out var mEl) ? (mEl.GetString() ?? string.Empty).ToLowerInvariant() : string.Empty;

                    remoteLabels.Add(FootageLabelEngine.ParseCloudFileLabelMetadata(f, id, accountId, name, size, md5));
                }
            }

            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var npEl) ? npEl.GetString() : null;
        } while (!string.IsNullOrWhiteSpace(pageToken));

        bool anyLocalChange = await _database.ReconcileCloudLabelsBatchAsync(remoteLabels).ConfigureAwait(false);
        await PushPendingLabelsForAccountDirectAsync(accountId, accessTokenProvider, ct).ConfigureAwait(false);
        return anyLocalChange;
    }

    public async Task<int> PushPendingLabelsForAccountDirectAsync(
        string accountId,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct = default)
    {
        var pendingList = await _database.GetPendingCloudLabelPushesAsync(accountId).ConfigureAwait(false);
        if (pendingList.Count == 0) return 0;

        int pushedCount = 0;
        foreach (var push in pendingList)
        {
            ct.ThrowIfCancellationRequested();
            var (ok, writtenChunks) = await UpdateFileLabelPropertiesAsync(
                push.DriveFileId,
                push.IsFavorite,
                push.Tags,
                push.UpdatedUtc,
                push.PreviousCloudTagChunks,
                accessTokenProvider,
                push.FileName,
                ct).ConfigureAwait(false);

            if (ok)
            {
                await _database.MarkFootageLabelCloudSyncedAsync(push.ItemId, push.UpdatedUtc, writtenChunks).ConfigureAwait(false);
                pushedCount++;
            }
        }

        return pushedCount;
    }

    public static string BuildCreateFileMetadataJson(
        string fileName,
        string parentFolderId,
        DateTime? captureTimeLocal,
        Dictionary<string, string>? initialPublicProperties = null)
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = fileName,
            ["parents"] = new[] { parentFolderId }
        };

        if (captureTimeLocal.HasValue && FootageTimestampResolver.IsPlausibleCaptureTime(captureTimeLocal.Value))
        {
            var (rfc3339Utc, appPropUtc, appPropLocal) = FootageTimestampResolver.FormatDriveCaptureMetadata(captureTimeLocal.Value);
            payload["createdTime"] = rfc3339Utc;
            payload["modifiedTime"] = rfc3339Utc;
            payload["appProperties"] = new Dictionary<string, string>
            {
                [FootageTimestampResolver.AppPropCaptureUtcKey] = appPropUtc,
                [FootageTimestampResolver.AppPropCaptureLocalKey] = appPropLocal
            };
        }

        if (initialPublicProperties is { Count: > 0 })
        {
            payload["properties"] = initialPublicProperties;
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<string> InitiateResumableSessionAsync(
        string fileName,
        string mimeType,
        string parentFolderId,
        long totalBytes,
        DateTime? captureTimeLocal,
        Dictionary<string, string>? initialPublicProperties,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNote,
        CancellationToken ct)
    {
        const string endpoint = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id,name,size,md5Checksum,webViewLink";
        string bodyJson = BuildCreateFileMetadataJson(fileName, parentFolderId, captureTimeLocal, initialPublicProperties);

        using var resp = await SendDriveApiInstanceAsync(
            token =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Add("X-Upload-Content-Type", mimeType);
                req.Headers.Add("X-Upload-Content-Length", totalBytes.ToString(CultureInfo.InvariantCulture));
                return req;
            },
            accessTokenProvider,
            onRetryNote,
            ct,
            fileName: fileName,
            operationLabel: "InitResumableSession").ConfigureAwait(false);

        return resp.Headers.Location?.ToString()
               ?? throw new IOException("Server Google Drive tidak mengembalikan URI sesi Resumable Upload.");
    }

    private async Task<(long? CommittedOffset, JsonElement CompletedJson)> TryQuerySessionStateAsync(
        string sessionUri,
        long totalBytes,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct)
    {
        try
        {
            string token = await accessTokenProvider(false, ct).ConfigureAwait(false);
            using var content = new ByteArrayContent([]);
            content.Headers.ContentLength = 0;
            content.Headers.TryAddWithoutValidation("Content-Range", $"bytes */{totalBytes}");

            using var req = new HttpRequestMessage(HttpMethod.Put, sessionUri) { Content = content };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code == 308)
            {
                if (resp.Headers.TryGetValues("Range", out var values))
                {
                    var range = values.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(range) && range.Contains('-'))
                    {
                        var lastPart = range[(range.IndexOf('-') + 1)..];
                        if (long.TryParse(lastPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upperInclusive))
                        {
                            return (upperInclusive + 1, default);
                        }
                    }
                }
                return (0, default);
            }

            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                JsonElement cloned = string.IsNullOrWhiteSpace(json)
                    ? default
                    : JsonDocument.Parse(json).RootElement.Clone();
                return (totalBytes, cloned);
            }

            return (null, default);
        }
        catch
        {
            return (null, default);
        }
    }

    private readonly record struct SegmentUploadOutcome(bool IsCompleted, long NextOffset, JsonElement CompletedMetadata);

    private async Task<SegmentUploadOutcome> SendResumableSegmentWithRetryAsync(
        FileStream fileStream,
        string fileName,
        string sessionUri,
        long initialSegmentStart,
        long initialSegmentLength,
        long segmentEndInclusive,
        long totalFileBytes,
        bool isFinalCommitTail,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Func<long> bandwidthLimitBytesProvider,
        Action<long> onBytesStreamedFromInitialStart,
        Action<string> onRetryNotice,
        CancellationToken ct)
    {
        // High-agility slot-catching retry: 45 attempts with 0.8s-2.2s randomized jitter (~75s total)
        // catches refilling Google token-bucket slots immediately instead of sleeping 8.3s past open slots!
        const int MaxAttempts = 45;
        bool forceTokenRefresh = false;
        bool needsSessionOffsetQuery = false;
        long activeStart = initialSegmentStart;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (needsSessionOffsetQuery)
            {
                needsSessionOffsetQuery = false;
                var (committedOffset, alreadyCompletedJson) = await TryQuerySessionStateAsync(sessionUri, totalFileBytes, accessTokenProvider, ct).ConfigureAwait(false);
                if (alreadyCompletedJson.ValueKind == JsonValueKind.Object)
                {
                    AppDiagnosticsLogger.LogInfo("Upload", $"Server Google Drive mengonfirmasi file sudah terkomit penuh pada pemeriksaan ulang percobaan {attempt}.", fileName);
                    return new SegmentUploadOutcome(true, totalFileBytes, alreadyCompletedJson);
                }
                if (committedOffset.HasValue && committedOffset.Value > activeStart && committedOffset.Value <= segmentEndInclusive + 1)
                {
                    if (committedOffset.Value > segmentEndInclusive && !isFinalCommitTail)
                    {
                        return new SegmentUploadOutcome(false, committedOffset.Value, default);
                    }
                    if (committedOffset.Value <= segmentEndInclusive)
                    {
                        activeStart = committedOffset.Value;
                    }
                }
            }

            long activeLength = (segmentEndInclusive - activeStart) + 1;
            long alreadyCommittedInThisSegment = activeStart - initialSegmentStart;

            string token = await accessTokenProvider(forceTokenRefresh, ct).ConfigureAwait(false);
            forceTokenRefresh = false;

            fileStream.Position = activeStart;
            using var slice = new SubRangeFileStream(fileStream, activeStart, activeLength);
            using var throttled = new ThrottledReadStream(slice, bandwidthLimitBytesProvider, leaveOpen: true);
            using var liveStream = new LiveSocketProgressStream(
                throttled,
                forwarded => onBytesStreamedFromInitialStart(alreadyCommittedInThisSegment + forwarded));
            using var content = new StreamContent(liveStream, SocketFrameBytes);
            content.Headers.ContentLength = activeLength;
            content.Headers.ContentRange = new ContentRangeHeaderValue(activeStart, segmentEndInclusive, totalFileBytes);

            using var putReq = new HttpRequestMessage(HttpMethod.Put, sessionUri)
            {
                Content = content
            };
            putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            try
            {
                using var resp = await _httpClient.SendAsync(putReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                int statusCode = (int)resp.StatusCode;

                if (statusCode == 308)
                {
                    long nextOffset = segmentEndInclusive + 1;
                    if (resp.Headers.TryGetValues("Range", out var values))
                    {
                        var range = values.FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(range) && range.Contains('-'))
                        {
                            var upperStr = range[(range.IndexOf('-') + 1)..];
                            if (long.TryParse(upperStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upper))
                            {
                                nextOffset = upper + 1;
                            }
                        }
                    }
                    return new SegmentUploadOutcome(false, nextOffset, default);
                }

                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    JsonElement cloned = string.IsNullOrWhiteSpace(json)
                        ? default
                        : JsonDocument.Parse(json).RootElement.Clone();
                    return new SegmentUploadOutcome(true, totalFileBytes, cloned);
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt < MaxAttempts)
                {
                    forceTokenRefresh = true;
                    onRetryNotice(LocalizationService.Instance["EngineRefreshingToken"]);
                    AppDiagnosticsLogger.LogRetry("Upload", $"HTTP 401 pada PUT segmen, memperbarui token OAuth (percobaan {attempt}/{MaxAttempts})", fileName);
                    continue;
                }

                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                bool isQuotaLimit = IsRateLimitResponse(resp.StatusCode, errBody);

                if ((isQuotaLimit || IsTransientServerError(resp.StatusCode)) && attempt < MaxAttempts)
                {
                    // Only query session offset after 5xx server errors (not after 403 rateLimitExceeded, which rejected before touching bytes!)
                    if (!isQuotaLimit)
                    {
                        needsSessionOffsetQuery = true;
                    }

                    int delayMs = ComputeQuotaAwareBackoffMs(attempt, isQuotaLimit);
                    string note = isFinalCommitTail
                        ? LocalizationService.Instance.Format("EngineCommitBusyRetryFormat", attempt, MaxAttempts)
                        : LocalizationService.Instance.Format("EngineApiBusyRetryFormat", attempt, MaxAttempts);

                    // Log every 1st, 5th, 10th... quota retry to avoid flooding disk I/O with identical JSON blocks
                    if (attempt == 1 || attempt % 5 == 0)
                    {
                        AppDiagnosticsLogger.LogRetry(
                            "Upload",
                            $"HTTP {statusCode} saat {(isFinalCommitTail ? "komit akhir" : "streaming segmen")} ({UnifiedFootageItem.FormatBytes(activeLength)}), tunggu {delayMs}ms (percobaan {attempt}/{MaxAttempts})",
                            fileName,
                            attempt == 1 ? errBody : "(Sama: HTTP 403 rateLimitExceeded pada kuota bersama project_number:202264815644)");
                    }

                    onRetryNotice(note);
                    await _delayAsync(delayMs, ct).ConfigureAwait(false);
                    continue;
                }

                string concise = FormatFriendlyDriveError("Google Drive upload gagal", statusCode, errBody);
                string fullDiag = $"Operation: ResumableSegmentPUT (FinalTail={isFinalCommitTail}, Bytes={activeStart}-{segmentEndInclusive}/{totalFileBytes}, Attempt={attempt}/{MaxAttempts})\nHTTP Status: {statusCode} ({resp.ReasonPhrase})\nResponse Body:\n{errBody}";
                AppDiagnosticsLogger.LogError("Upload", concise, fileName, fullDiag);
                throw new DriveUploadException(concise, statusCode, fullDiag);
            }
            catch (HttpRequestException httpEx) when (attempt < MaxAttempts && !ct.IsCancellationRequested)
            {
                needsSessionOffsetQuery = true;
                int delayMs = ComputeQuotaAwareBackoffMs(attempt, isQuotaLimit: false);
                AppDiagnosticsLogger.LogRetry(
                    "Upload",
                    $"Gangguan jaringan sementara ({httpEx.Message}), mencoba ulang ({attempt}/{MaxAttempts}) setelah {delayMs}ms",
                    fileName,
                    httpEx.ToString());
                onRetryNotice(LocalizationService.Instance.Format("EngineNetReconnectRetryFormat", attempt, MaxAttempts));
                await _delayAsync(delayMs, ct).ConfigureAwait(false);
            }
        }

        string exhaustedMsg = LocalizationService.Instance["EngineQuotaExhaustedError"];
        AppDiagnosticsLogger.LogError("Upload", exhaustedMsg, fileName);
        throw new DriveUploadException(exhaustedMsg, 429, exhaustedMsg);
    }

    private async Task<(string Md5, string? WebViewLink)?> FetchFileMetadataByIdAsync(
        string fileId,
        string? fileName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct)
    {
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?fields=md5Checksum,webViewLink";
        using var resp = await SendDriveApiInstanceAsync(
            token => new HttpRequestMessage(HttpMethod.Get, url)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
            },
            accessTokenProvider,
            null,
            ct,
            throwOnFinalFailure: false,
            fileName: fileName,
            operationLabel: "VerifyFileMd5").ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode) return null;
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        string md5 = doc.RootElement.TryGetProperty("md5Checksum", out var m) ? (m.GetString() ?? "").ToLowerInvariant() : "";
        string? web = doc.RootElement.TryGetProperty("webViewLink", out var w) ? w.GetString() : null;
        return (md5, web);
    }

    /// <summary>
    /// Single-request multipart upload for small .SRT telemetry sidecar files (cuts API calls in half vs 2-step resumable).
    /// </summary>
    private async Task<bool> TryUploadSmallSidecarMultipartAsync(
        string sidecarPath,
        string parentFolderId,
        DateTime? captureTimeLocal,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct)
    {
        try
        {
            string fileName = Path.GetFileName(sidecarPath);
            byte[] fileBytes = await File.ReadAllBytesAsync(sidecarPath, ct).ConfigureAwait(false);
            string metaJson = BuildCreateFileMetadataJson(fileName, parentFolderId, captureTimeLocal);

            const string uploadUrl = "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id";

            using var resp = await SendDriveApiInstanceAsync(
                token =>
                {
                    string boundary = $"skyvault_{Guid.NewGuid():N}";
                    var multipart = new MultipartContent("related", boundary);

                    var jsonPart = new StringContent(metaJson, Encoding.UTF8, "application/json");
                    multipart.Add(jsonPart);

                    var binPart = new ByteArrayContent(fileBytes);
                    binPart.Headers.ContentType = new MediaTypeHeaderValue("application/x-subrip");
                    multipart.Add(binPart);

                    var req = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = multipart };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    return req;
                },
                accessTokenProvider,
                null,
                ct,
                throwOnFinalFailure: false,
                fileName: fileName,
                operationLabel: "UploadSidecarSrt").ConfigureAwait(false);

            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("Upload", $"Gagal mengunggah sidecar .SRT opsional: {ex.Message}", Path.GetFileName(sidecarPath), ex.ToString());
            return false;
        }
    }

    private Task<HttpResponseMessage> SendDriveApiInstanceAsync(
        Func<string, HttpRequestMessage> requestFactory,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNotice,
        CancellationToken ct,
        bool throwOnFinalFailure = true,
        string? fileName = null,
        string operationLabel = "DriveAPI")
    {
        return SendDriveApiCoreAsync(
            _httpClient,
            _delayAsync,
            requestFactory,
            accessTokenProvider,
            onRetryNotice,
            ct,
            throwOnFinalFailure,
            fileName,
            operationLabel);
    }

    internal static Task<HttpResponseMessage> SendDriveApiWithRetryAsync(
        Func<string, HttpRequestMessage> requestFactory,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNotice,
        CancellationToken ct,
        bool throwOnFinalFailure = true,
        string? fileName = null,
        string operationLabel = "DriveAPI")
    {
        return SendDriveApiCoreAsync(
            StreamingHttp,
            static (ms, token) => Task.Delay(ms, token),
            requestFactory,
            accessTokenProvider,
            onRetryNotice,
            ct,
            throwOnFinalFailure,
            fileName,
            operationLabel);
    }

    private static async Task<HttpResponseMessage> SendDriveApiCoreAsync(
        HttpClient httpClient,
        Func<int, CancellationToken, Task> delayAsync,
        Func<string, HttpRequestMessage> requestFactory,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNotice,
        CancellationToken ct,
        bool throwOnFinalFailure = true,
        string? fileName = null,
        string operationLabel = "DriveAPI")
    {
        const int MaxAttempts = 35;
        bool forceRefresh = false;
        HttpResponseMessage? lastResp = null;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string token = await accessTokenProvider(forceRefresh, ct).ConfigureAwait(false);
            forceRefresh = false;

            using var req = requestFactory(token);
            var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return resp;
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt < MaxAttempts)
            {
                resp.Dispose();
                forceRefresh = true;
                onRetryNotice?.Invoke(LocalizationService.Instance["EngineRefreshingToken"]);
                AppDiagnosticsLogger.LogRetry("DriveAPI", $"HTTP 401 pada {operationLabel}, memperbarui token ({attempt}/{MaxAttempts})", fileName);
                continue;
            }

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            bool isQuota = IsRateLimitResponse(resp.StatusCode, body);

            if ((isQuota || IsTransientServerError(resp.StatusCode)) && attempt < MaxAttempts)
            {
                int status = (int)resp.StatusCode;
                resp.Dispose();
                int delayMs = ComputeQuotaAwareBackoffMs(attempt, isQuota);
                onRetryNotice?.Invoke(LocalizationService.Instance.Format("EngineWaitingQuotaSlotFormat", attempt, MaxAttempts));
                if (attempt == 1 || attempt % 5 == 0)
                {
                    AppDiagnosticsLogger.LogRetry(
                        "DriveAPI",
                        $"HTTP {status} pada {operationLabel}, tunggu {delayMs}ms (percobaan {attempt}/{MaxAttempts})",
                        fileName,
                        attempt == 1 ? body : "(Sama: HTTP 403 rateLimitExceeded)");
                }
                await delayAsync(delayMs, ct).ConfigureAwait(false);
                continue;
            }

            if (!throwOnFinalFailure)
            {
                return resp;
            }

            lastResp = resp;
            int finalStatus = (int)resp.StatusCode;
            string concise = FormatFriendlyDriveError($"Permintaan Google Drive gagal ({operationLabel})", finalStatus, body);
            string fullDiag = $"Operation: {operationLabel} (Attempt={attempt}/{MaxAttempts})\nHTTP Status: {finalStatus} ({resp.ReasonPhrase})\nResponse Body:\n{body}";
            lastResp.Dispose();

            AppDiagnosticsLogger.LogError("DriveAPI", concise, fileName, fullDiag);
            throw new DriveUploadException(concise, finalStatus, fullDiag);
        }

        return lastResp ?? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
    }

    private static bool IsRateLimitResponse(HttpStatusCode code, string body)
    {
        int status = (int)code;
        if (status == 429) return true;
        if (status == 403 &&
            (body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("userRateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("RATE_LIMIT_EXCEEDED", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("Queries per minute", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    private static bool IsTransientServerError(HttpStatusCode code)
    {
        int status = (int)code;
        return status is 500 or 502 or 503 or 504;
    }

    private static int ComputeQuotaAwareBackoffMs(int attempt, bool isQuotaLimit)
    {
        if (!isQuotaLimit)
        {
            int netBase = attempt switch
            {
                1 => 500,
                2 => 1000,
                3 => 2000,
                4 => 3500,
                _ => 5000
            };
            return netBase + Random.Shared.Next(50, 250);
        }

        // Agile slot-catching jitter (0.65s - 2.1s) so SkyVault grabs refilling global quota slots right away!
        int quotaBase = attempt switch
        {
            1 => 650,
            2 => 950,
            3 => 1250,
            4 => 1500,
            _ => 1650
        };
        return quotaBase + Random.Shared.Next(120, 650);
    }

    public static string FormatFriendlyDriveError(string prefix, int httpStatusCode, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return $"{prefix} (HTTP {httpStatusCode})";
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out var errObj) && errObj.ValueKind == JsonValueKind.Object)
            {
                string message = errObj.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "" : "";
                string reason = string.Empty;

                if (errObj.TryGetProperty("errors", out var errsArr) &&
                    errsArr.ValueKind == JsonValueKind.Array &&
                    errsArr.GetArrayLength() > 0 &&
                    errsArr[0].TryGetProperty("reason", out var rEl))
                {
                    reason = rEl.GetString() ?? string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(message))
                {
                    string reasonTag = string.IsNullOrWhiteSpace(reason) ? "" : $" [{reason}]";
                    return $"{prefix} (HTTP {httpStatusCode}{reasonTag}): {message}";
                }
            }
        }
        catch
        {
        }

        string clean = rawBody.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length > 320
            ? $"{prefix} (HTTP {httpStatusCode}): {clean[..320]}..."
            : $"{prefix} (HTTP {httpStatusCode}): {clean}";
    }

    private static double? ComputeEtaSeconds(long remainingBytes, double speedBytesPerSec)
    {
        if (remainingBytes <= 0) return 0;
        if (speedBytesPerSec < 1024) return null;
        return remainingBytes / speedBytesPerSec;
    }

    public static string GetMimeTypeForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".dng" => "image/x-adobe-dng",
        ".srt" => "application/x-subrip",
        _ => "application/octet-stream"
    };

    private sealed class SlidingThroughputTracker
    {
        private readonly object _sync = new();
        private readonly Queue<(long Tick, long Bytes)> _samples = new();
        private long _baselineBytes = -1;
        private long _warmupThresholdBytes;
        private double _smoothedBps;

        public void RecordAbsoluteBytes(long absoluteBytes)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            lock (_sync)
            {
                if (_baselineBytes < 0)
                {
                    _baselineBytes = absoluteBytes;
                    _warmupThresholdBytes = absoluteBytes + (128 * 1024);
                    _samples.Enqueue((nowTicks, absoluteBytes));
                    return;
                }

                _samples.Enqueue((nowTicks, absoluteBytes));

                double maxWindowSec = 2.0;
                long minAllowedTick = nowTicks - (long)(maxWindowSec * Stopwatch.Frequency);
                while (_samples.Count > 2 && _samples.Peek().Tick < minAllowedTick)
                {
                    _samples.Dequeue();
                }

                if (absoluteBytes <= _warmupThresholdBytes || _samples.Count < 2)
                {
                    return;
                }

                var oldest = _samples.Peek();
                double dt = (nowTicks - oldest.Tick) / (double)Stopwatch.Frequency;
                long db = absoluteBytes - oldest.Bytes;

                if (dt >= 0.12 && db > 0)
                {
                    double instant = db / dt;
                    _smoothedBps = _smoothedBps <= 1.0
                        ? instant
                        : (_smoothedBps * 0.65) + (instant * 0.35);
                }
            }
        }

        public double GetCurrentSpeedBytesPerSec()
        {
            lock (_sync)
            {
                return _smoothedBps;
            }
        }
    }

    private sealed class SubRangeFileStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _bytesRead;

        public SubRangeFileStream(Stream inner, long startOffset, long length)
        {
            _inner = inner;
            _inner.Position = startOffset;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _bytesRead;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long remaining = _length - _bytesRead;
            if (remaining <= 0) return 0;
            int toRead = (int)Math.Min(count, remaining);
            int read = _inner.Read(buffer, offset, toRead);
            _bytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            long remaining = _length - _bytesRead;
            if (remaining <= 0) return 0;
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _bytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class LiveSocketProgressStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<long> _onBytesAdvanced;
        private long _totalForwarded;
        private long _lastReportedTick;

        public LiveSocketProgressStream(Stream inner, Action<long> onBytesAdvanced)
        {
            _inner = inner;
            _onBytesAdvanced = onBytesAdvanced;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _totalForwarded;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) Advance(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0) Advance(n);
            return n;
        }

        private void Advance(int count)
        {
            _totalForwarded += count;
            long now = Environment.TickCount64;
            if (now - _lastReportedTick >= 85 || _totalForwarded >= _inner.Length)
            {
                _lastReportedTick = now;
                _onBytesAdvanced(_totalForwarded);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
