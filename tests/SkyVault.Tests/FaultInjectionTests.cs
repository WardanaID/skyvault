using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth.OAuth2.Responses;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class FaultInjectionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SkyVaultDatabase _db;

    public FaultInjectionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SkyVault_FaultTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SkyVaultDatabase(Path.Combine(_tempDir, "fault_test.db"));
    }

    // =========================================================================
    // 1. RESUMABLE UPLOAD ENGINE FAULT INJECTION (TCP DROP, 308 RESUME, 401/429/503, MD5 MISMATCH, CANCEL)
    // =========================================================================

    [Fact]
    public async Task UploadEngine_FaultInjection_RecoversFromMidStreamSocketDrop_ResumesAt308Offset_AndVerifiesMd5()
    {
        await _db.InitializeAsync();

        // 600 KB payload => Segment 1 = 512 KB (2x256 KB), Final Tail = 88 KB
        const int totalSize = 600 * 1024;
        byte[] payload = new byte[totalSize];
        new Random(42).NextBytes(payload);
        string expectedMd5 = Convert.ToHexStringLower(MD5.HashData(payload));

        string videoPath = Path.Combine(_tempDir, "DJI_FAULT_DROP.MP4");
        await File.WriteAllBytesAsync(videoPath, payload);

        var job = new UploadJobRecord
        {
            JobId = "job_fault_drop_1",
            FileName = "DJI_FAULT_DROP.MP4",
            SourcePath = videoPath,
            SizeBytes = totalSize,
            Md5Checksum = expectedMd5,
            TargetAccountId = "acc_fault",
            TargetAccountEmail = "pilot@gmail.com",
            Status = FootageSyncStatus.Queued
        };
        await _db.UpsertUploadJobAsync(job);

        byte[] receivedOnServer = new byte[totalSize];
        long committedOnServer = 0;
        int putAttempts = 0;
        bool simulatedDropFired = false;
        const string sessionUri = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=fault_drop_01";

        var handler = new FaultHttpHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.ToString();

            if (req.Method == HttpMethod.Get && url.Contains("/drive/v3/files?q=", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"files":[{"id":"1FolderValidId12345"}]}""");
            }

            if (req.Method == HttpMethod.Post && url.Contains("uploadType=resumable", StringComparison.Ordinal))
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri(sessionUri);
                return initResp;
            }

            if (req.Method == HttpMethod.Put && url == sessionUri)
            {
                string? contentRange = req.Content?.Headers.TryGetValues("Content-Range", out var vals) == true
                    ? vals.FirstOrDefault()
                    : null;

                // Session offset probe: bytes */total
                if (contentRange is not null && contentRange.StartsWith("bytes */", StringComparison.Ordinal))
                {
                    var probe = new HttpResponseMessage((HttpStatusCode)308);
                    if (committedOnServer > 0)
                    {
                        probe.Headers.TryAddWithoutValidation("Range", $"bytes=0-{committedOnServer - 1}");
                    }
                    return probe;
                }

                putAttempts++;
                byte[] chunk = await req.Content!.ReadAsByteArrayAsync(ct);
                var rangeHeader = req.Content.Headers.ContentRange!;
                long from = rangeHeader.From!.Value;
                long to = rangeHeader.To!.Value;

                // Inject a mid-stream socket reset on first bulk PUT after server persisted only the first 256 KB!
                if (!simulatedDropFired && from == 0)
                {
                    simulatedDropFired = true;
                    const int partialCommitted = DriveResumableUploadEngine.ResumableBlockUnitBytes;
                    Buffer.BlockCopy(chunk, 0, receivedOnServer, 0, partialCommitted);
                    committedOnServer = partialCommitted;
                    throw new HttpRequestException("Simulated mid-stream TCP connection reset");
                }

                // After recovery probe, the engine MUST resume cleanly from exact committed offset!
                Assert.Equal(committedOnServer, from);
                Buffer.BlockCopy(chunk, 0, receivedOnServer, (int)from, chunk.Length);
                committedOnServer = to + 1;

                if (committedOnServer < totalSize)
                {
                    var partialResp = new HttpResponseMessage((HttpStatusCode)308);
                    partialResp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{committedOnServer - 1}");
                    return partialResp;
                }

                string serverMd5 = Convert.ToHexStringLower(MD5.HashData(receivedOnServer));
                return JsonResponse(
                    HttpStatusCode.OK,
                    $$"""{"id":"1RealDriveFileId987654","name":"DJI_FAULT_DROP.MP4","size":"{{totalSize}}","md5Checksum":"{{serverMd5}}"}""");
            }

            throw new InvalidOperationException($"Unexpected HTTP request: {req.Method} {url}");
        });

        var engine = new DriveResumableUploadEngine(_db, handler, delayAsync: (_, _) => Task.CompletedTask);
        var input = new UploadExecutionInput(
            job.JobId,
            job.FileName,
            videoPath,
            CompanionSrtPath: null,
            StagingPath: null,
            UseStaging: false,
            totalSize,
            expectedMd5,
            "acc_fault",
            "pilot@gmail.com",
            "1RootFolderValidId123",
            "SkyVault Drone Footage",
            "CustomOAuth",
            SessionLabel: "Bali",
            CaptureTimeLocal: new DateTime(2026, 12, 1, 8, 30, 0),
            ResumableSessionUri: null);

        var cloudRecord = await engine.ExecuteResumableUploadAsync(
            input,
            (_, _) => Task.FromResult("valid_token"),
            () => 0L,
            onProgress: null,
            CancellationToken.None);

        Assert.True(simulatedDropFired);
        Assert.Equal(3, putAttempts); // 1 dropped + 1 resumed remainder of segment 1 + 1 final commit tail
        Assert.Equal(payload, receivedOnServer);
        Assert.Equal(expectedMd5, cloudRecord.Md5Checksum);
        Assert.Equal("1RealDriveFileId987654", cloudRecord.DriveFileId);

        var savedCloud = Assert.Single(await _db.GetActiveCloudFilesAsync());
        Assert.Equal(expectedMd5, savedCloud.Md5Checksum);
    }

    [Fact]
    public async Task UploadEngine_FaultInjection_Handles401Refresh_403RateLimit_429_And503Retries()
    {
        await _db.InitializeAsync();

        byte[] payload = Encoding.UTF8.GetBytes("SMALL_DRONE_CLIP_FOR_RETRY_FAULT_INJECTION_TEST_PAYLOAD");
        string expectedMd5 = Convert.ToHexStringLower(MD5.HashData(payload));
        string videoPath = Path.Combine(_tempDir, "DJI_RETRY.MP4");
        await File.WriteAllBytesAsync(videoPath, payload);

        var job = new UploadJobRecord
        {
            JobId = "job_retry_1",
            FileName = "DJI_RETRY.MP4",
            SourcePath = videoPath,
            SizeBytes = payload.Length,
            Md5Checksum = expectedMd5,
            TargetAccountId = "acc_retry",
            TargetAccountEmail = "pilot@gmail.com"
        };
        await _db.UpsertUploadJobAsync(job);

        int putCall = 0;
        int forceRefreshCalls = 0;
        string currentToken = "expired_token";
        const string sessionUri = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=retry_01";

        var handler = new FaultHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();

            if (req.Method == HttpMethod.Get && url.Contains("/drive/v3/files?q=", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"files":[{"id":"1FolderRetryId12345"}]}"""));
            }

            if (req.Method == HttpMethod.Post && url.Contains("uploadType=resumable", StringComparison.Ordinal))
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri(sessionUri);
                return Task.FromResult(initResp);
            }

            if (req.Method == HttpMethod.Put && url == sessionUri)
            {
                string? cr = req.Content?.Headers.TryGetValues("Content-Range", out var crVals) == true ? crVals.FirstOrDefault() : null;
                if (cr is not null && cr.StartsWith("bytes */", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage((HttpStatusCode)308));
                }

                putCall++;
                return putCall switch
                {
                    1 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)),
                    2 => Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, """{"error":{"code":403,"message":"Queries per minute","errors":[{"reason":"rateLimitExceeded"}]}}""")),
                    3 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("Rate limited") }),
                    4 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Backend unavailable") }),
                    _ => Task.FromResult(
                        req.Headers.Authorization?.Parameter == "refreshed_token"
                            ? JsonResponse(HttpStatusCode.OK, $$"""{"id":"1DriveRetrySuccessId","name":"DJI_RETRY.MP4","size":"{{payload.Length}}","md5Checksum":"{{expectedMd5}}"}""")
                            : new HttpResponseMessage(HttpStatusCode.Unauthorized))
                };
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {url}");
        });

        var engine = new DriveResumableUploadEngine(_db, handler, delayAsync: (_, _) => Task.CompletedTask);
        var input = new UploadExecutionInput(
            job.JobId, job.FileName, videoPath, null, null, false,
            payload.Length, expectedMd5, "acc_retry", "pilot@gmail.com",
            "1RootRetryFolderId12", "SkyVault Drone Footage", "Rclone", "",
            new DateTime(2026, 12, 1, 9, 0, 0), null);

        var record = await engine.ExecuteResumableUploadAsync(
            input,
            (forceRefresh, _) =>
            {
                if (forceRefresh)
                {
                    forceRefreshCalls++;
                    currentToken = "refreshed_token";
                }
                return Task.FromResult(currentToken);
            },
            () => 0L,
            null,
            CancellationToken.None);

        Assert.Equal(1, forceRefreshCalls);
        Assert.Equal(5, putCall);
        Assert.Equal("1DriveRetrySuccessId", record.DriveFileId);
    }

    [Fact]
    public async Task UploadEngine_FaultInjection_RejectsServerMd5Mismatch_AndDoesNotPersistCorruptCloudRecord()
    {
        await _db.InitializeAsync();

        byte[] payload = Encoding.UTF8.GetBytes("ORIGINAL_VIDEO_BYTES_MUST_MATCH_MD5");
        string localMd5 = Convert.ToHexStringLower(MD5.HashData(payload));
        string videoPath = Path.Combine(_tempDir, "DJI_CORRUPT_SERVER.MP4");
        await File.WriteAllBytesAsync(videoPath, payload);

        const string sessionUri = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=md5_bad";
        var handler = new FaultHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get)
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"files":[{"id":"1FolderMd5Id123456"}]}"""));
            if (req.Method == HttpMethod.Post)
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK);
                r.Headers.Location = new Uri(sessionUri);
                return Task.FromResult(r);
            }
            return Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                $$"""{"id":"1CorruptServerFileId","name":"DJI_CORRUPT_SERVER.MP4","size":"{{payload.Length}}","md5Checksum":"deadbeefdeadbeefdeadbeefdeadbeef"}"""));
        });

        var engine = new DriveResumableUploadEngine(_db, handler, delayAsync: (_, _) => Task.CompletedTask);
        var input = new UploadExecutionInput(
            "job_md5_bad", "DJI_CORRUPT_SERVER.MP4", videoPath, null, null, false,
            payload.Length, localMd5, "acc_1", "pilot@gmail.com",
            "1RootFolderValidId123", "SkyVault Drone Footage", "Rclone", "",
            new DateTime(2026, 12, 1, 10, 0, 0), null);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.ExecuteResumableUploadAsync(input, (_, _) => Task.FromResult("tok"), () => 0L, null, CancellationToken.None));

        Assert.Empty(await _db.GetActiveCloudFilesAsync());
    }

    [Fact]
    public async Task UploadEngine_FaultInjection_PropagatesCancellationMidUpload()
    {
        await _db.InitializeAsync();

        byte[] payload = new byte[128 * 1024];
        string localMd5 = Convert.ToHexStringLower(MD5.HashData(payload));
        string videoPath = Path.Combine(_tempDir, "DJI_CANCEL_MID.MP4");
        await File.WriteAllBytesAsync(videoPath, payload);

        using var cts = new CancellationTokenSource();
        const string sessionUri = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=cancel_mid";

        var handler = new FaultHttpHandler((req, ct) =>
        {
            if (req.Method == HttpMethod.Get)
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"files":[{"id":"1FolderCancelId123"}]}"""));
            if (req.Method == HttpMethod.Post)
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK);
                r.Headers.Location = new Uri(sessionUri);
                return Task.FromResult(r);
            }

            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var engine = new DriveResumableUploadEngine(_db, handler, delayAsync: (_, _) => Task.CompletedTask);
        var input = new UploadExecutionInput(
            "job_cancel_mid", "DJI_CANCEL_MID.MP4", videoPath, null, null, false,
            payload.Length, localMd5, "acc_1", "pilot@gmail.com",
            "1RootFolderValidId123", "SkyVault Drone Footage", "Rclone", "",
            new DateTime(2026, 12, 1, 10, 0, 0), null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.ExecuteResumableUploadAsync(input, (_, _) => Task.FromResult("tok"), () => 0L, null, cts.Token));

        Assert.Empty(await _db.GetActiveCloudFilesAsync());
    }

    // =========================================================================
    // 2. STRICT FAIL-CLOSED SHA-256 AUTO-UPDATER FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task Updater_StrictSha256_SucceedsWhenPeHeaderAndManifestHashMatch()
    {
        string stagingDir = Path.Combine(_tempDir, "upd_ok");
        byte[] validPe = [(byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00];
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(validPe));
        string manifest = $"{expectedSha}  SkyVault-Setup-win-x64.exe\n";

        var handler = new FaultHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) });
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest, Encoding.UTF8) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var svc = new AppUpdateService(customStateDir: _tempDir, customUpdatesStagingDir: stagingDir, httpMessageHandler: handler);
        var release = BuildRelease(validPe.Length, checksumUrl: "https://github.com/WardanaID/skyvault/releases/download/v2.0.0/SHA256SUMS.txt");

        string downloadedPath = await svc.DownloadAndVerifyInstallerAsync(release, null);

        Assert.True(File.Exists(downloadedPath));
        Assert.Equal(validPe, await File.ReadAllBytesAsync(downloadedPath));
        Assert.Empty(Directory.GetFiles(stagingDir, "*.part"));
    }

    [Fact]
    public async Task Updater_StrictSha256_FailsClosedOnMissingManifest_HttpErrors_MissingEntry_Mismatch_InvalidPe_InsecureUrl_AndNetDrop()
    {
        byte[] validPe = [(byte)'M', (byte)'Z', 0x90, 0x00, 0x11, 0x22, 0x33, 0x44];
        string wrongSha = new string('a', 64);

        // Case 1: Missing ChecksumsDownloadUrl -> strictly rejected BEFORE download
        string dir1 = Path.Combine(_tempDir, "upd_no_manifest");
        int requestsMade = 0;
        var svcNoManifest = new AppUpdateService(customUpdatesStagingDir: dir1, httpMessageHandler: new FaultHttpHandler((_, _) =>
        {
            requestsMade++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) });
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcNoManifest.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length, checksumUrl: null), null));
        Assert.Equal(0, requestsMade);

        // Case 2: SHA256SUMS.txt returns HTTP 404 -> fails closed & deletes .part
        string dir2 = Path.Combine(_tempDir, "upd_sum_404");
        var svcSum404 = new AppUpdateService(customUpdatesStagingDir: dir2, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcSum404.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir2));

        // Case 3: SHA256SUMS.txt does not contain entry for SkyVault-Setup-win-x64.exe -> fails closed & deletes .part
        string dir3 = Path.Combine(_tempDir, "upd_sum_missing_entry");
        var svcMissingEntry = new AppUpdateService(customUpdatesStagingDir: dir3, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongSha}  other-file.zip\n") })));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcMissingEntry.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir3));

        // Case 4: SHA-256 hash mismatch -> fails closed & deletes .part
        string dir4 = Path.Combine(_tempDir, "upd_sha_mismatch");
        var svcMismatch = new AppUpdateService(customUpdatesStagingDir: dir4, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongSha}  SkyVault-Setup-win-x64.exe\n") })));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcMismatch.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir4));

        // Case 5: Non-PE payload (HTML error masquerading as 200 OK) -> fails closed & deletes .part
        string dir5 = Path.Combine(_tempDir, "upd_non_pe");
        byte[] fakeHtml = Encoding.UTF8.GetBytes("<html>502 Bad Gateway</html>");
        string htmlSha = Convert.ToHexStringLower(SHA256.HashData(fakeHtml));
        var svcNonPe = new AppUpdateService(customUpdatesStagingDir: dir5, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeHtml) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{htmlSha}  SkyVault-Setup-win-x64.exe\n") })));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcNonPe.DownloadAndVerifyInstallerAsync(BuildRelease(fakeHtml.Length), null));
        Assert.Empty(Directory.GetFiles(dir5));

        // Case 6: Insecure http:// URL -> rejected
        string dir6 = Path.Combine(_tempDir, "upd_http");
        var svcInsecure = new AppUpdateService(customUpdatesStagingDir: dir6, httpMessageHandler: new FaultHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcInsecure.DownloadAndVerifyInstallerAsync(
                BuildRelease(validPe.Length, installerUrl: "http://github.com/WardanaID/skyvault/releases/download/v2.0.0/SkyVault-Setup-win-x64.exe"),
                null));

        // Case 7: Mid-stream download exception -> cleans up .part file
        string dir7 = Path.Combine(_tempDir, "upd_drop");
        var svcDrop = new AppUpdateService(customUpdatesStagingDir: dir7, httpMessageHandler: new FaultHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FaultingReadStream(validPe, failAfterBytes: 4))
            })));
        await Assert.ThrowsAsync<IOException>(() =>
            svcDrop.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir7));
    }

    // =========================================================================
    // 3. MANDATORY LIVE VERIFICATION BEFORE DELETION FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task FreeUpSpace_MandatoryLiveVerification_FailsClosedOnNullVerifier_NetworkFault_AndLocalSizeDrift()
    {
        await _db.InitializeAsync();
        var cleanup = new StagingAndCleanupService(_db);

        // Tamper DB setting to False -> LoadSettingsAsync MUST still enforce VerifyLiveBeforeDelete == true
        await _db.SaveSettingsAsync(new AppSettingsModel());
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_tempDir, "fault_test.db")}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE app_settings SET SettingValue = 'False' WHERE SettingKey = 'VerifyLiveBeforeDelete'";
            await cmd.ExecuteNonQueryAsync();
        }
        var loadedSettings = await _db.LoadSettingsAsync();
        Assert.True(loadedSettings.VerifyLiveBeforeDelete);

        string mp4 = Path.Combine(_tempDir, "DJI_LIVE_GUARD.MP4");
        byte[] content = Encoding.UTF8.GetBytes("PRECIOUS_4K_DRONE_CLIP_PROTECTED_BY_LIVE_VERIFY");
        await File.WriteAllBytesAsync(mp4, content);
        string md5 = await StreamingHashService.ComputeFileMd5Async(mp4);

        var verifiedItem = new UnifiedFootageItem
        {
            FileName = "DJI_LIVE_GUARD.MP4",
            SizeBytes = content.Length,
            Md5Checksum = md5,
            CloudMd5Checksum = md5,
            LocalFilePath = mp4,
            CloudFileId = "1RealGoogleDriveFileId123",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "pilot@gmail.com",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        // Synthetic localfallback ID MUST be locked out of plan!
        string fallbackMp4 = Path.Combine(_tempDir, "DJI_SYNTHETIC.MP4");
        await File.WriteAllBytesAsync(fallbackMp4, content);
        var syntheticItem = new UnifiedFootageItem
        {
            FileName = "DJI_SYNTHETIC.MP4",
            SizeBytes = content.Length,
            Md5Checksum = md5,
            CloudMd5Checksum = md5,
            LocalFilePath = fallbackMp4,
            CloudFileId = "localfallback:0123456789abcdef0123456789abcdef",
            CloudAccountId = "acc_1",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        var plan = cleanup.BuildFreeUpSpacePlan(_tempDir, [verifiedItem, syntheticItem]);
        Assert.Single(plan.VerifiedCandidates);
        Assert.Equal(1, plan.LockedUnuploadedCount);

        // 1. Null liveVerifier is strictly forbidden (cannot bypass!)
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            cleanup.ExecuteFreeUpSpaceAsync(plan, liveVerifier: null!));
        Assert.True(File.Exists(mp4));

        // 2. Network exception during live verification -> FAIL-CLOSED (file skipped & preserved!)
        var (delNetErr, _, skipNetErr) = await cleanup.ExecuteFreeUpSpaceAsync(
            plan,
            liveVerifier: (_, _, _, _, _) => throw new HttpRequestException("Simulated offline network during live verify"));
        Assert.Equal(0, delNetErr);
        Assert.Equal(1, skipNetErr);
        Assert.True(File.Exists(mp4));

        // 3. Local file mutated on disk between plan and delete -> size drift caught & preserved!
        await File.WriteAllBytesAsync(mp4, Encoding.UTF8.GetBytes("MODIFIED_SHORTER"));
        bool verifierInvoked = false;
        var (delDrift, _, skipDrift) = await cleanup.ExecuteFreeUpSpaceAsync(
            plan,
            liveVerifier: (_, _, _, _, _) =>
            {
                verifierInvoked = true;
                return Task.FromResult(true);
            });
        Assert.Equal(0, delDrift);
        Assert.Equal(1, skipDrift);
        Assert.False(verifierInvoked);
        Assert.True(File.Exists(mp4));
    }

    // =========================================================================
    // 4. STAGING FILE PROTECTION ON CANCEL & ATOMIC STAGING FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task StagingProtection_PreservesStagedFilesOnCancel_AndGuardsAgainstPostFormatSdCollision()
    {
        await _db.InitializeAsync();
        var stagingSvc = new StagingAndCleanupService(_db);

        string sdDir = Path.Combine(_tempDir, "FakeSD");
        string stgDir = Path.Combine(_tempDir, "StagingBuffer");
        Directory.CreateDirectory(sdDir);

        string sdMp4 = Path.Combine(sdDir, "DJI_0001.MP4");
        string sdSrt = Path.Combine(sdDir, "DJI_0001.SRT");
        byte[] flightABytes = Encoding.UTF8.GetBytes("FLIGHT_A_ORIGINAL_4K_DRONE_CLIP_DATA_123456");
        await File.WriteAllBytesAsync(sdMp4, flightABytes);
        await File.WriteAllTextAsync(sdSrt, "1\n00:00:00,000 --> 00:00:01,000\nALT: 80m");
        string flightAMd5 = await StreamingHashService.ComputeFileMd5Async(sdMp4);

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_0001.MP4",
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5,
            LocalFilePath = sdMp4,
            LocalSrtPath = sdSrt,
            CaptureTimeLocal = new DateTime(2026, 12, 1, 7, 15, 0)
        };

        string stagedMp4 = await stagingSvc.StageItemToPcAsync(item, stgDir);
        string stagedSrt = Path.ChangeExtension(stagedMp4, ".SRT");
        Assert.True(File.Exists(stagedMp4));
        Assert.True(File.Exists(stagedSrt));

        var job = new UploadJobRecord
        {
            JobId = "job_stg_1",
            FileName = "DJI_0001.MP4",
            SourcePath = sdMp4,
            CompanionSrtPath = sdSrt,
            StagingPath = stagedMp4,
            UseStaging = true,
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5,
            Status = FootageSyncStatus.Uploading
        };

        // 1. Default cancel policy preserves staged file even while SD card is still inserted
        var resPolicy = await stagingSvc.CleanStagedCopyOnCancelAsync(job, allowDeleteWhenSourceVerifiedIntact: false);
        Assert.Equal(StagingCleanupDecision.PreservedByCancelPolicy, resPolicy.Decision);
        Assert.False(resPolicy.WasDeleted);
        Assert.True(File.Exists(stagedMp4));
        Assert.True(File.Exists(stagedSrt));

        // 2. Direct CleanStagedCopyIfPresent refuses to delete an unverified Uploading job
        var resUnverified = stagingSvc.CleanStagedCopyIfPresent(job);
        Assert.Equal(StagingCleanupDecision.PreservedAsOnlyRemainingCopy, resUnverified.Decision);
        Assert.False(resUnverified.WasDeleted);
        Assert.True(File.Exists(stagedMp4));

        // 3. Simulate SD card unplugged -> EVEN WITH allowDeleteWhenSourceVerifiedIntact=true, staging MUST be preserved!
        File.Delete(sdMp4);
        var resUnplugged = await stagingSvc.CleanStagedCopyOnCancelAsync(job, allowDeleteWhenSourceVerifiedIntact: true);
        Assert.Equal(StagingCleanupDecision.PreservedAsOnlyRemainingCopy, resUnplugged.Decision);
        Assert.False(resUnplugged.WasDeleted);
        Assert.True(File.Exists(stagedMp4));
        Assert.True(File.Exists(stagedSrt));

        // 4. Simulate SD card formatted and new Flight B clip created with SAME name and SAME byte length, different MD5!
        byte[] flightBBytes = Encoding.UTF8.GetBytes("FLIGHT_B_BRANDNEW_4K_DRONE_CLIP_DATA_999999");
        Assert.Equal(flightABytes.Length, flightBBytes.Length);
        await File.WriteAllBytesAsync(sdMp4, flightBBytes);

        var resCollision = await stagingSvc.CleanStagedCopyOnCancelAsync(job, allowDeleteWhenSourceVerifiedIntact: true);
        Assert.Equal(StagingCleanupDecision.PreservedAsOnlyRemainingCopy, resCollision.Decision);
        Assert.False(resCollision.WasDeleted);
        Assert.True(File.Exists(stagedMp4));

        // 5. Post-upload cleanup rejects synthetic or mismatched CloudFileRecord
        var badCloud = new CloudFileRecord
        {
            DriveFileId = "localfallback:123456",
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5
        };
        var resBadCloud = stagingSvc.CleanStagedCopyAfterVerifiedUpload(job, badCloud);
        Assert.False(resBadCloud.WasDeleted);
        Assert.True(File.Exists(stagedMp4));

        // 6. Post-upload cleanup deletes staging ONLY after verified real Drive ID + matching size + matching MD5
        var goodCloud = new CloudFileRecord
        {
            DriveFileId = "1RealGoogleDriveFileId999",
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5
        };
        var resVerified = stagingSvc.CleanStagedCopyAfterVerifiedUpload(job, goodCloud);
        Assert.Equal(StagingCleanupDecision.DeletedAfterCloudVerification, resVerified.Decision);
        Assert.True(resVerified.WasDeleted);
        Assert.False(File.Exists(stagedMp4));
        Assert.False(File.Exists(stagedSrt));
    }

    [Fact]
    public async Task StageItemToPc_CancelledMidCopy_RemovesPartialTempFile()
    {
        await _db.InitializeAsync();
        var stagingSvc = new StagingAndCleanupService(_db);

        string sdMp4 = Path.Combine(_tempDir, "DJI_LARGE_CANCEL.MP4");
        await File.WriteAllBytesAsync(sdMp4, new byte[4 * 1024 * 1024]);
        string stgDir = Path.Combine(_tempDir, "CancelStaging");

        using var cts = new CancellationTokenSource();
        var item = new UnifiedFootageItem
        {
            FileName = "DJI_LARGE_CANCEL.MP4",
            SizeBytes = 4 * 1024 * 1024,
            LocalFilePath = sdMp4
        };

        var cancelOnFirstChunk = new Progress<double>(_ => cts.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stagingSvc.StageItemToPcAsync(item, stgDir, cancelOnFirstChunk, cts.Token));

        Assert.Empty(Directory.GetFiles(stgDir));
    }

    // =========================================================================
    // 5. GOOGLE DRIVE TOKEN ENCRYPTION (DPAPI) & CORRUPTION FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task TokenEncryption_CustomOAuthDataStore_EncryptsAtRest_MigratesLegacyPlaintext_AndHandlesCorruption()
    {
        string tokenDir = Path.Combine(_tempDir, "CustomOAuthTokens");
        var store = new DpapiEncryptedDataStore(tokenDir);

        const string secretAccess = "ya29.SUPER_SECRET_OAUTH_ACCESS_TOKEN_12345";
        const string secretRefresh = "1//0g_SUPER_SECRET_REFRESH_TOKEN_67890";

        var token = new TokenResponse
        {
            AccessToken = secretAccess,
            RefreshToken = secretRefresh,
            TokenType = "Bearer",
            ExpiresInSeconds = 3600,
            Scope = "https://www.googleapis.com/auth/drive"
        };

        await store.StoreAsync("user", token);

        string[] storedFiles = Directory.GetFiles(tokenDir);
        string encFile = Assert.Single(storedFiles);
        Assert.EndsWith(DpapiEncryptedDataStore.EncryptedExtension, encFile, StringComparison.OrdinalIgnoreCase);

        // Verify raw file bytes on disk NEVER contain plaintext access_token or refresh_token!
        byte[] rawDiskBytes = await File.ReadAllBytesAsync(encFile);
        Assert.True(DpapiTokenProtector.IsProtectedBlob(rawDiskBytes));
        string rawAscii = Encoding.UTF8.GetString(rawDiskBytes);
        Assert.DoesNotContain(secretAccess, rawAscii, StringComparison.Ordinal);
        Assert.DoesNotContain(secretRefresh, rawAscii, StringComparison.Ordinal);

        // Round-trip read returns exact token fields
        var loaded = await store.GetAsync<TokenResponse>("user");
        Assert.NotNull(loaded);
        Assert.Equal(secretAccess, loaded.AccessToken);
        Assert.Equal(secretRefresh, loaded.RefreshToken);

        // Fault injection: corrupted ciphertext returns null cleanly instead of crashing app
        byte[] tampered = (byte[])rawDiskBytes.Clone();
        tampered[^1] ^= 0xFF;
        tampered[^5] ^= 0xAA;
        await File.WriteAllBytesAsync(encFile, tampered);
        var corruptedLoad = await store.GetAsync<TokenResponse>("user");
        Assert.Null(corruptedLoad);

        // Legacy plaintext FileDataStore auto-migration
        string legacyDir = Path.Combine(_tempDir, "LegacyOAuthTokens");
        Directory.CreateDirectory(legacyDir);
        string legacyKey = DpapiEncryptedDataStore.GenerateStoredKey("user", typeof(TokenResponse));
        string legacyFile = Path.Combine(legacyDir, legacyKey);
        await File.WriteAllTextAsync(
            legacyFile,
            $$"""{"access_token":"{{secretAccess}}","refresh_token":"{{secretRefresh}}","token_type":"Bearer","expires_in":3600}""");

        var migratingStore = new DpapiEncryptedDataStore(legacyDir);
        var migrated = await migratingStore.GetAsync<TokenResponse>("user");
        Assert.NotNull(migrated);
        Assert.Equal(secretAccess, migrated.AccessToken);
        Assert.Equal(secretRefresh, migrated.RefreshToken);
        Assert.False(File.Exists(legacyFile)); // Legacy plaintext file securely wiped!
        Assert.True(File.Exists(legacyFile + DpapiEncryptedDataStore.EncryptedExtension));
    }

    [Fact]
    public async Task TokenEncryption_RcloneVault_EncryptsAtRest_MigratesLegacyConf_CleansOrphans_AndHandlesCorruption()
    {
        await _db.InitializeAsync();
        string appRoot = Path.Combine(_tempDir, "RcloneEncryptedAppRoot");
        Directory.CreateDirectory(appRoot);

        const string secretAccess = "ya29.RCLONE_SECRET_ACCESS_TOKEN_ABCDE";
        const string secretRefresh = "1//0g_RCLONE_SECRET_REFRESH_TOKEN_XYZ";
        string tokenJson = $$"""{"access_token":"{{secretAccess}}","token_type":"Bearer","refresh_token":"{{secretRefresh}}","expiry":"2099-01-01T00:00:00Z"}""";

        // Plant an orphaned ephemeral config from a simulated crash + a legacy plaintext rclone_vault.conf
        string orphanEphemeral = Path.Combine(appRoot, ".rclone_ephemeral_deadbeef.conf");
        await File.WriteAllTextAsync(orphanEphemeral, "[sv_old]\ntype = drive\ntoken = stale");

        string legacyConf = Path.Combine(appRoot, "rclone_vault.conf");
        await File.WriteAllTextAsync(
            legacyConf,
            $"[sv_legacy_acc]\ntype = drive\nscope = drive\ntoken = {tokenJson}\n",
            Encoding.UTF8);

        var rcloneSvc = new RcloneDriveService(_db, appRoot);

        // Constructor MUST sweep orphan ephemeral files AND migrate plaintext rclone_vault.conf -> rclone_vault.dpapi!
        Assert.False(File.Exists(orphanEphemeral));
        Assert.False(File.Exists(legacyConf));
        Assert.True(File.Exists(rcloneSvc.EncryptedVaultPath));

        byte[] vaultBytes = await File.ReadAllBytesAsync(rcloneSvc.EncryptedVaultPath);
        Assert.True(DpapiTokenProtector.IsProtectedBlob(vaultBytes));
        string rawText = Encoding.UTF8.GetString(vaultBytes);
        Assert.DoesNotContain(secretAccess, rawText, StringComparison.Ordinal);
        Assert.DoesNotContain(secretRefresh, rawText, StringComparison.Ordinal);

        Assert.True(rcloneSvc.TryReadTokenFromVaultConfig("sv_legacy_acc", out string readAccess, out var expiry));
        Assert.Equal(secretAccess, readAccess);
        Assert.True(expiry.Year >= 2099);

        // Adding a new remote keeps disk encrypted and readable
        rcloneSvc.WriteOrUpdateDriveRemoteInConfig("sv_second_acc", tokenJson.Replace(secretAccess, "ya29.SECOND_ACCOUNT_TOKEN"));
        Assert.True(rcloneSvc.TryReadTokenFromVaultConfig("sv_second_acc", out string secondAccess, out _));
        Assert.Equal("ya29.SECOND_ACCOUNT_TOKEN", secondAccess);
        Assert.False(File.Exists(legacyConf));

        // Removing remote deletes only that remote
        rcloneSvc.RemoveRemoteFromConfig("sv_second_acc");
        Assert.False(rcloneSvc.TryReadTokenFromVaultConfig("sv_second_acc", out _, out _));
        Assert.True(rcloneSvc.TryReadTokenFromVaultConfig("sv_legacy_acc", out _, out _));

        // Fault injection: corrupted vault blob fails safely without throwing
        await File.WriteAllBytesAsync(rcloneSvc.EncryptedVaultPath, [0x01, 0x02, 0x03, 0x04]);
        Assert.False(rcloneSvc.TryReadTokenFromVaultConfig("sv_legacy_acc", out _, out _));
    }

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

    private static AppUpdateCheckResult BuildRelease(
        long sizeBytes,
        string? installerUrl = "https://github.com/WardanaID/skyvault/releases/download/v2.0.0/SkyVault-Setup-win-x64.exe",
        string? checksumUrl = "https://github.com/WardanaID/skyvault/releases/download/v2.0.0/SHA256SUMS.txt")
    {
        return new AppUpdateCheckResult(
            IsUpdateAvailable: true,
            CurrentVersion: "1.1.2",
            LatestVersion: "2.0.0",
            ReleaseTitle: "SkyVault v2.0.0",
            ReleaseNotes: "- Security hardening",
            HtmlReleaseUrl: "https://github.com/WardanaID/skyvault/releases/tag/v2.0.0",
            InstallerDownloadUrl: installerUrl,
            InstallerFileName: "SkyVault-Setup-win-x64.exe",
            InstallerSizeBytes: sizeBytes,
            PortableDownloadUrl: null,
            ChecksumsDownloadUrl: checksumUrl,
            PublishedAtUtc: DateTime.UtcNow,
            StatusMessage: "Update available");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class FaultHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private sealed class FaultingReadStream(byte[] data, int failAfterBytes) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= failAfterBytes)
            {
                throw new IOException("Simulated stream disconnect mid-download");
            }
            int toCopy = Math.Min(count, Math.Min(failAfterBytes - _pos, data.Length - _pos));
            Buffer.BlockCopy(data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= failAfterBytes)
            {
                throw new IOException("Simulated stream disconnect mid-download");
            }
            int toCopy = Math.Min(buffer.Length, Math.Min(failAfterBytes - _pos, data.Length - _pos));
            data.AsSpan(_pos, toCopy).CopyTo(buffer.Span);
            _pos += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
