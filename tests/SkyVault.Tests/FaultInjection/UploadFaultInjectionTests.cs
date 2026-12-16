using System.Net;
using System.Security.Cryptography;
using System.Text;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class UploadFaultInjectionTests : FaultInjectionTestBase
{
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
}
