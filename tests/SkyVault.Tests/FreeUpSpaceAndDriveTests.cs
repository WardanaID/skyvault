using System.Text;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class FreeUpSpaceAndDriveTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SkyVaultDatabase _db;

    public FreeUpSpaceAndDriveTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SkyVault_SafetyTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SkyVaultDatabase(Path.Combine(_tempDir, "safety.db"));
    }

    [Fact]
    public async Task FreeUpSpace_DeletesOnly100PercentMd5VerifiedFiles_AndLocksAllUnuploadedOrMismatched()
    {
        await _db.InitializeAsync();
        var cleanup = new StagingAndCleanupService(_db);

        // 1. Safe verified clip (+ .LRF + .SRT)
        string safeMp4 = Path.Combine(_tempDir, "DJI_SAFE.MP4");
        string safeLrf = Path.Combine(_tempDir, "DJI_SAFE.LRF");
        string safeSrt = Path.Combine(_tempDir, "DJI_SAFE.SRT");
        byte[] safeBytes = Encoding.UTF8.GetBytes("VERIFIED_CLOUD_VIDEO_CONTENT_001");
        await File.WriteAllBytesAsync(safeMp4, safeBytes);
        await File.WriteAllBytesAsync(safeLrf, new byte[512]);
        await File.WriteAllTextAsync(safeSrt, "telemetry");
        string safeMd5 = await StreamingHashService.ComputeFileMd5Async(safeMp4);

        // 2. Unuploaded clip (MUST NOT BE DELETED)
        string unuploadedMp4 = Path.Combine(_tempDir, "DJI_NEW_UNUPLOADED.MP4");
        await File.WriteAllBytesAsync(unuploadedMp4, Encoding.UTF8.GetBytes("PRECIOUS_UNUPLOADED_FOOTAGE"));

        // 3. Mismatched checksum clip (MUST NOT BE DELETED even if marked SyncedBoth)
        string mismatchMp4 = Path.Combine(_tempDir, "DJI_MISMATCH.MP4");
        byte[] mismatchBytes = Encoding.UTF8.GetBytes("DIFFERENT_LOCAL_BYTES");
        await File.WriteAllBytesAsync(mismatchMp4, mismatchBytes);

        var catalog = new List<UnifiedFootageItem>
        {
            new()
            {
                FileName = "DJI_SAFE.MP4",
                SizeBytes = safeBytes.Length,
                Md5Checksum = safeMd5,
                CloudMd5Checksum = safeMd5,
                LocalFilePath = safeMp4,
                LocalProxyPath = safeLrf,
                LocalSrtPath = safeSrt,
                CloudFileId = "cloud_safe_1",
                CloudAccountId = "acc_1",
                CloudAccountEmail = "warda@gmail.com",
                CloudHasCompanionSrt = true,
                SyncStatus = FootageSyncStatus.SyncedBoth
            },
            new()
            {
                FileName = "DJI_NEW_UNUPLOADED.MP4",
                SizeBytes = new FileInfo(unuploadedMp4).Length,
                Md5Checksum = "abc123",
                LocalFilePath = unuploadedMp4,
                SyncStatus = FootageSyncStatus.LocalOnly
            },
            new()
            {
                FileName = "DJI_MISMATCH.MP4",
                SizeBytes = mismatchBytes.Length,
                Md5Checksum = "11111111111111111111111111111111",
                CloudMd5Checksum = "22222222222222222222222222222222",
                LocalFilePath = mismatchMp4,
                CloudFileId = "cloud_bad_1",
                CloudAccountId = "acc_1",
                SyncStatus = FootageSyncStatus.SyncedBoth
            }
        };

        var plan = cleanup.BuildFreeUpSpacePlan(_tempDir, catalog);

        Assert.Single(plan.VerifiedCandidates);
        Assert.Equal(2, plan.LockedUnuploadedCount);

        var (deletedClips, freedBytes, skipped) = await cleanup.ExecuteFreeUpSpaceAsync(
            plan,
            liveVerifier: (_, _, _, _, _) => Task.FromResult(true));

        Assert.Equal(1, deletedClips);
        Assert.Equal(0, skipped);
        Assert.True(freedBytes > safeBytes.Length);

        // Verified safe clip + sidecars removed
        Assert.False(File.Exists(safeMp4));
        Assert.False(File.Exists(safeLrf));
        Assert.False(File.Exists(safeSrt));

        // Unuploaded & mismatched clips strictly preserved!
        Assert.True(File.Exists(unuploadedMp4));
        Assert.True(File.Exists(mismatchMp4));
    }

    [Fact]
    public async Task FreeUpSpace_SkipsDeletion_WhenLiveServerReportsTrashedOrMissing()
    {
        await _db.InitializeAsync();
        var cleanup = new StagingAndCleanupService(_db);

        string mp4 = Path.Combine(_tempDir, "DJI_TRASHED_ON_CLOUD.MP4");
        byte[] content = Encoding.UTF8.GetBytes("CLOUD_FILE_WAS_MOVED_TO_TRASH");
        await File.WriteAllBytesAsync(mp4, content);
        string md5 = await StreamingHashService.ComputeFileMd5Async(mp4);

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_TRASHED_ON_CLOUD.MP4",
            SizeBytes = content.Length,
            Md5Checksum = md5,
            CloudMd5Checksum = md5,
            LocalFilePath = mp4,
            CloudFileId = "trashed_id",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "warda@gmail.com",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        var plan = cleanup.BuildFreeUpSpacePlan(_tempDir, [item]);
        var (deleted, _, skipped) = await cleanup.ExecuteFreeUpSpaceAsync(
            plan,
            liveVerifier: (_, _, _, _, _) => Task.FromResult(false)); // Live server says Trashed!

        Assert.Equal(0, deleted);
        Assert.Equal(1, skipped);
        Assert.True(File.Exists(mp4)); // Local SD card file protected!
    }

    [Fact]
    public async Task FreeUpSpace_MarshalsObservableModelUpdatesViaUiDispatcher_AndSkipsLockedFilesGracefully()
    {
        await _db.InitializeAsync();
        var cleanup = new StagingAndCleanupService(_db);

        string lockedMp4 = Path.Combine(_tempDir, "DJI_LOCKED.MP4");
        string cleanMp4 = Path.Combine(_tempDir, "DJI_CLEAN_ASYNC.MP4");
        byte[] lockedBytes = Encoding.UTF8.GetBytes("LOCKED_BY_PLAYER_CONTENT");
        byte[] cleanBytes = Encoding.UTF8.GetBytes("VERIFIED_CLEAN_ASYNC_CONTENT");
        await File.WriteAllBytesAsync(lockedMp4, lockedBytes);
        await File.WriteAllBytesAsync(cleanMp4, cleanBytes);
        string lockedMd5 = await StreamingHashService.ComputeFileMd5Async(lockedMp4);
        string cleanMd5 = await StreamingHashService.ComputeFileMd5Async(cleanMp4);

        var lockedItem = new UnifiedFootageItem
        {
            FileName = "DJI_LOCKED.MP4",
            SizeBytes = lockedBytes.Length,
            Md5Checksum = lockedMd5,
            CloudMd5Checksum = lockedMd5,
            LocalFilePath = lockedMp4,
            CloudFileId = "1RealGoogleDriveFileIdLocked",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "warda@gmail.com",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        var cleanItem = new UnifiedFootageItem
        {
            FileName = "DJI_CLEAN_ASYNC.MP4",
            SizeBytes = cleanBytes.Length,
            Md5Checksum = cleanMd5,
            CloudMd5Checksum = cleanMd5,
            LocalFilePath = cleanMp4,
            CloudFileId = "1RealGoogleDriveFileIdClean",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "warda@gmail.com",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        bool insideUiDispatch = false;
        int dispatchCalls = 0;
        int offDispatcherPropertyChanges = 0;
        int onDispatcherPropertyChanges = 0;

        cleanItem.PropertyChanged += (_, _) =>
        {
            if (insideUiDispatch) onDispatcherPropertyChanges++;
            else offDispatcherPropertyChanges++;
        };

        var plan = cleanup.BuildFreeUpSpacePlan(_tempDir, [lockedItem, cleanItem]);
        Assert.Equal(2, plan.VerifiedCandidates.Count);

        using (new FileStream(lockedMp4, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (deleted, freedBytes, skipped) = await cleanup.ExecuteFreeUpSpaceAsync(
                plan,
                liveVerifier: async (_, _, _, _, _) =>
                {
                    await Task.Run(() => Thread.Sleep(5)).ConfigureAwait(false);
                    return true;
                },
                dispatchToUi: action =>
                {
                    dispatchCalls++;
                    insideUiDispatch = true;
                    try
                    {
                        action();
                    }
                    finally
                    {
                        insideUiDispatch = false;
                    }
                });

            Assert.Equal(1, deleted);
            Assert.Equal(1, skipped);
            Assert.Equal(cleanBytes.Length, freedBytes);
        }

        Assert.Equal(1, dispatchCalls);
        Assert.Equal(0, offDispatcherPropertyChanges);
        Assert.True(onDispatcherPropertyChanges > 0);
        Assert.False(File.Exists(cleanMp4));
        Assert.Null(cleanItem.LocalFilePath);
        Assert.Equal(FootageSyncStatus.CloudOnly, cleanItem.SyncStatus);

        // Locked file must remain untouched and keep SyncedBoth status
        Assert.True(File.Exists(lockedMp4));
        Assert.Equal(lockedMp4, lockedItem.LocalFilePath);
        Assert.Equal(FootageSyncStatus.SyncedBoth, lockedItem.SyncStatus);
    }

    [Fact]
    public async Task FreeUpSpace_FallsBackToCapturedSynchronizationContext_WhenDispatchCallbackIsOmitted()
    {
        await _db.InitializeAsync();
        var cleanup = new StagingAndCleanupService(_db);

        string mp4 = Path.Combine(_tempDir, "DJI_SYNCCONTEXT.MP4");
        byte[] content = Encoding.UTF8.GetBytes("SYNCCONTEXT_MARSHAL_TEST");
        await File.WriteAllBytesAsync(mp4, content);
        string md5 = await StreamingHashService.ComputeFileMd5Async(mp4);

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_SYNCCONTEXT.MP4",
            SizeBytes = content.Length,
            Md5Checksum = md5,
            CloudMd5Checksum = md5,
            LocalFilePath = mp4,
            CloudFileId = "1RealGoogleDriveFileIdSyncCtx",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "warda@gmail.com",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        var plan = cleanup.BuildFreeUpSpacePlan(_tempDir, [item]);
        var spySyncContext = new SpySynchronizationContext();
        int offContextPropChanges = 0;
        item.PropertyChanged += (_, _) =>
        {
            if (!ReferenceEquals(SynchronizationContext.Current, spySyncContext))
            {
                offContextPropChanges++;
            }
        };

        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(spySyncContext);
        try
        {
            var (deleted, _, skipped) = await cleanup.ExecuteFreeUpSpaceAsync(
                plan,
                liveVerifier: (_, _, _, _, _) => Task.Run(() => true));

            Assert.Equal(1, deleted);
            Assert.Equal(0, skipped);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.True(spySyncContext.PostCount > 0);
        Assert.Equal(0, offContextPropChanges);
        Assert.Equal(FootageSyncStatus.CloudOnly, item.SyncStatus);
    }

    private sealed class SpySynchronizationContext : SynchronizationContext
    {
        public int PostCount { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var prev = Current;
                SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                finally
                {
                    SetSynchronizationContext(prev);
                }
            });
        }
    }

    [Fact]
    public async Task DriveFolderBuilder_And_ThrottledStream_PreserveIntegrity()
    {
        var (year, dateWithSession) = GoogleDriveSyncService.BuildTargetSubfolderSegments(
            new DateTime(2026, 11, 28, 15, 30, 0),
            "Pantai: Melasti / Bali?");

        Assert.Equal("2026", year);
        Assert.Equal("2026-11-28 - Pantai Melasti Bali", dateWithSession);

        byte[] sourceBytes = new byte[65536];
        Random.Shared.NextBytes(sourceBytes);

        using var ms = new MemoryStream(sourceBytes);
        using var throttled = new ThrottledReadStream(ms, () => 512 * 1024); // 512 KB/s
        using var dest = new MemoryStream();
        await throttled.CopyToAsync(dest);

        Assert.Equal(sourceBytes, dest.ToArray());
    }

    [Fact]
    public async Task Mp4CloudKeyframeService_SynthesizesAndRoundTripsValidFaststartMoov()
    {
        byte[] dummyTkhd = new byte[92];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(dummyTkhd.AsSpan(0, 4), 92u);
        System.Text.Encoding.ASCII.GetBytes("tkhd", dummyTkhd.AsSpan(4, 4));
        dummyTkhd[11] = 3;

        byte[] dummyStsd = new byte[32];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(dummyStsd.AsSpan(0, 4), 32u);
        System.Text.Encoding.ASCII.GetBytes("stsd", dummyStsd.AsSpan(4, 4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(dummyStsd.AsSpan(12, 4), 1u);

        var sourceIndex = new Mp4VideoIndex
        {
            Timescale = 30000,
            TotalDuration = 900000, // 30.0s
            RawTkhdBox = dummyTkhd,
            RawStsdBox = dummyStsd,
            SampleCount = 90,
            SampleSizes = Enumerable.Range(0, 90).Select(i => i % 30 == 0 ? 400_000 : 25_000).ToArray(),
            SampleOffsets = Enumerable.Range(0, 90).Select(i => 1024L + (i * 50_000L)).ToArray(),
            SamplePts = Enumerable.Range(0, 91).Select(i => (ulong)(i * 10000)).ToArray(),
            SyncSampleIndices = [0, 30, 60]
        };

        var streamPlan = Mp4CloudKeyframeService.BuildStreamingKeyframePlan(sourceIndex);
        Assert.NotNull(streamPlan);
        Assert.Equal(3, streamPlan!.Slices.Count);
        Assert.Equal(1_200_000L, streamPlan.TotalCloudPayloadBytes);

        // Extract synthesized moov (starts right after 32-byte ftyp, ends 16 bytes before mdat header end)
        ReadOnlySpan<byte> synthesizedMoov = streamPlan.HeaderWithMdatBoxHeader.AsSpan(
            32,
            streamPlan.HeaderWithMdatBoxHeader.Length - 32 - 16);

        var reparsed = Mp4CloudKeyframeService.TryParseMoovBox(synthesizedMoov);
        Assert.NotNull(reparsed);
        Assert.Equal(30000u, reparsed!.Timescale);
        Assert.Equal(900000UL, reparsed.TotalDuration);
        Assert.Equal(3, reparsed.SampleCount);
        Assert.Equal(streamPlan.Slices[0].VirtualMdatOffset, reparsed.SampleOffsets[0]);
        Assert.Equal(streamPlan.Slices[2].VirtualMdatOffset, reparsed.SampleOffsets[2]);

        var db = new SkyVaultDatabase(Path.Combine(_tempDir, "settings_test.db"));
        await db.InitializeAsync();
        var s = await db.LoadSettingsAsync();
        Assert.Equal(CloudStreamQuality.Auto, s.CloudStreamQuality);

        s.CloudStreamQuality = CloudStreamQuality.DataSaver;
        await db.SaveSettingsAsync(s);
        var reloaded = await db.LoadSettingsAsync();
        Assert.Equal(CloudStreamQuality.DataSaver, reloaded.CloudStreamQuality);

        // Real Base64Url Google Drive IDs containing '_' and '-' must be accepted
        Assert.True(CloudStreamService.IsRealGoogleDriveFileId("1IcowORYIfT_N4i4JYc1btMe3koDj_wMe"));
        Assert.True(CloudStreamService.IsRealGoogleDriveFileId("1AOU7HaklQpPpbbj0YPqcyl4Aql2K7As_"));
        Assert.True(CloudStreamService.IsRealGoogleDriveFileId("1jfMTzkf3MDCcD-P11tuVH_cf3DV_iKm0"));

        // Local synthetic fallback IDs must be rejected
        Assert.False(CloudStreamService.IsRealGoogleDriveFileId("localfallback:0123456789abcdef0123456789abcdef"));
        Assert.False(CloudStreamService.IsRealGoogleDriveFileId("05901115638144873360_0123456789abcdef0123456789abcdef"));
        Assert.False(CloudStreamService.IsRealGoogleDriveFileId("sv_05901115638144873360_0123456789abcdef0123456789abcdef"));
    }

    [Fact]
    public void AppUpdateService_ParsesGitHubReleaseJsonAndVerifiesSha256Manifest()
    {
        const string sampleReleaseJson = """
            {
              "tag_name": "v1.2.4",
              "name": "SkyVault v1.2.4 — Faster Cloud Streaming",
              "body": "- Added adaptive stream quality\n- Improved .MP4 hover previews",
              "html_url": "https://github.com/WardanaID/skyvault/releases/tag/v1.2.4",
              "published_at": "2026-11-29T12:00:00Z",
              "assets": [
                {
                  "name": "SkyVault-Setup-win-x64.exe",
                  "size": 67128832,
                  "browser_download_url": "https://github.com/WardanaID/skyvault/releases/download/v1.2.4/SkyVault-Setup-win-x64.exe"
                },
                {
                  "name": "SkyVault-win-x64-portable.zip",
                  "size": 91226112,
                  "browser_download_url": "https://github.com/WardanaID/skyvault/releases/download/v1.2.4/SkyVault-win-x64-portable.zip"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 190,
                  "browser_download_url": "https://github.com/WardanaID/skyvault/releases/download/v1.2.4/SHA256SUMS.txt"
                }
              ]
            }
            """;

        var newerCheck = AppUpdateService.ParseGitHubLatestReleaseJson(sampleReleaseJson, new Version(1, 0, 0));
        Assert.True(newerCheck.IsUpdateAvailable);
        Assert.Equal("1.2.4", newerCheck.LatestVersion);
        Assert.Equal("SkyVault-Setup-win-x64.exe", newerCheck.InstallerFileName);
        Assert.Equal(67128832L, newerCheck.InstallerSizeBytes);
        Assert.NotNull(newerCheck.ChecksumsDownloadUrl);

        var sameCheck = AppUpdateService.ParseGitHubLatestReleaseJson(sampleReleaseJson, new Version(1, 2, 4));
        Assert.False(sameCheck.IsUpdateAvailable);

        const string sumsContent =
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  SkyVault-Setup-win-x64.exe\n" +
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  SkyVault-win-x64-portable.zip\n";

        string? parsedSha = AppUpdateService.ParseExpectedSha256ForAsset(sumsContent, "SkyVault-Setup-win-x64.exe");
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", parsedSha);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
        }
        catch { }
    }
}
