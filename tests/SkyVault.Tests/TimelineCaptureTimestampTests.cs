using System.Text;
using System.Text.Json;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class TimelineCaptureTimestampTests : IDisposable
{
    private readonly string _tempDir;

    public TimelineCaptureTimestampTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SkyVault_TimeTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void BuildCreateFileMetadataJson_EmbedsCreatedTimeModifiedTimeAndAppPropertiesWithinDriveLimits()
    {
        var captureLocal = new DateTime(2026, 11, 21, 10, 15, 23, DateTimeKind.Local);
        string json = DriveResumableUploadEngine.BuildCreateFileMetadataJson(
            "PTSC_1963.MP4",
            "folder_2026_11_21",
            captureLocal);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("PTSC_1963.MP4", root.GetProperty("name").GetString());
        Assert.Equal("folder_2026_11_21", root.GetProperty("parents")[0].GetString());

        string createdTime = root.GetProperty("createdTime").GetString()!;
        string modifiedTime = root.GetProperty("modifiedTime").GetString()!;
        Assert.Equal(createdTime, modifiedTime);
        Assert.EndsWith("Z", createdTime, StringComparison.Ordinal);

        var appProps = root.GetProperty("appProperties");
        string propUtc = appProps.GetProperty(FootageTimestampResolver.AppPropCaptureUtcKey).GetString()!;
        string propLocal = appProps.GetProperty(FootageTimestampResolver.AppPropCaptureLocalKey).GetString()!;

        // Google Drive API v3 enforces key + value <= 124 UTF-8 bytes per appProperties entry
        Assert.True(Encoding.UTF8.GetByteCount(FootageTimestampResolver.AppPropCaptureUtcKey + propUtc) <= 124);
        Assert.True(Encoding.UTF8.GetByteCount(FootageTimestampResolver.AppPropCaptureLocalKey + propLocal) <= 124);

        DateTime resolvedUtc = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(
            root,
            "PTSC_1963.MP4",
            "SkyVault Drone Footage/2026/2026-11-21");

        Assert.Equal(captureLocal, resolvedUtc.ToLocalTime());
    }

    [Fact]
    public void ResolveCloudFileJsonCaptureTimeUtc_PrefersCaptureDateOverDriveSyncCreatedTimeAcrossAllCases()
    {
        // Case 1: Uploaded via Rclone/Drive where createdTime = Dec 3 (sync date) and modifiedTime = Nov 21 (capture date)
        var expectedCaptureLocal = new DateTime(2026, 11, 21, 9, 30, 0, DateTimeKind.Local);
        string modIso = expectedCaptureLocal.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        const string syncIso = "2026-12-03T06:00:00.000Z";

        using var rcloneDoc = JsonDocument.Parse($$"""
            {
              "id": "1RcloneClip",
              "name": "PTSC_1960.MP4",
              "createdTime": "{{syncIso}}",
              "modifiedTime": "{{modIso}}"
            }
            """);

        DateTime rcloneResolvedLocal = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(
            rcloneDoc.RootElement,
            "PTSC_1960.MP4",
            "SkyVault Drone Footage/2026/2026-11-21").ToLocalTime();

        Assert.Equal(expectedCaptureLocal, rcloneResolvedLocal);

        // Case 2: Legacy upload where BOTH createdTime and modifiedTime on Drive were stamped with Dec 3 sync date,
        //         inside SkyVault's "2026-11-21 - Sungailiat" capture folder
        using var legacyDoc = JsonDocument.Parse($$"""
            {
              "id": "1LegacyAtomClip",
              "name": "PTSC_1963.MP4",
              "createdTime": "{{syncIso}}",
              "modifiedTime": "{{syncIso}}"
            }
            """);

        DateTime legacyResolvedLocal = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(
            legacyDoc.RootElement,
            "PTSC_1963.MP4",
            "SkyVault Drone Footage/2026/2026-11-21 - Sungailiat").ToLocalTime();

        Assert.Equal(new DateOnly(2026, 11, 21), DateOnly.FromDateTime(legacyResolvedLocal));

        // Case 3: Photo/DNG with EXIF imageMediaMetadata.time even when Drive createdTime & modifiedTime are Dec 3 sync date
        using var photoDoc = JsonDocument.Parse($$"""
            {
              "id": "1ExifPhoto",
              "name": "PTSC_1570.JPG",
              "createdTime": "{{syncIso}}",
              "modifiedTime": "{{syncIso}}",
              "imageMediaMetadata": {
                "width": 4000,
                "height": 3000,
                "time": "2026:11:21 16:40:15"
              }
            }
            """);

        DateTime photoResolvedLocal = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(
            photoDoc.RootElement,
            "PTSC_1570.JPG",
            "SkyVault Drone Footage").ToLocalTime();

        Assert.Equal(new DateTime(2026, 11, 21, 16, 40, 15), photoResolvedLocal);

        // Case 4: DJI filename timestamp always wins over later Drive sync timestamps
        using var djiDoc = JsonDocument.Parse($$"""
            {
              "id": "1DjiVideo",
              "name": "DJI_20261128164210_0043_D.MP4",
              "createdTime": "{{syncIso}}",
              "modifiedTime": "{{syncIso}}"
            }
            """);

        DateTime djiResolvedLocal = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(
            djiDoc.RootElement,
            "DJI_20261128164210_0043_D.MP4",
            "SkyVault Drone Footage").ToLocalTime();

        Assert.Equal(new DateTime(2026, 11, 28, 16, 42, 10), djiResolvedLocal);
    }

    [Fact]
    public async Task DatabaseSelfHeal_And_CloudReindex_KeepOriginalCaptureDateInsteadOfSyncDate()
    {
        string dbPath = Path.Combine(_tempDir, "heal_sync_date.db");
        var db = new SkyVaultDatabase(dbPath);
        await db.InitializeAsync();

        var exactCaptureLocal = new DateTime(2026, 11, 21, 15, 45, 10, DateTimeKind.Local);
        var syncTimeUtc = new DateTime(2026, 12, 3, 6, 0, 0, DateTimeKind.Utc);

        // Record original upload job with exact afternoon capture timestamp
        await db.UpsertUploadJobAsync(new UploadJobRecord
        {
            JobId = "job_1963",
            FileName = "PTSC_1963.MP4",
            SourcePath = @"F:\ATOM_001\DCIM\PTSC_1963.MP4",
            SizeBytes = 133_345_663,
            Md5Checksum = "f6dfd3bde7afe5344ef8f10f9234ccee",
            TargetAccountId = "acc_1",
            TargetAccountEmail = "pilot@gmail.com",
            CaptureTimeLocal = exactCaptureLocal,
            Status = FootageSyncStatus.SyncedBoth
        });

        // Simulate stale pre-fix cloud_files row that was overwritten with sync date (Dec 3)
        await db.UpsertCloudFileAsync(new CloudFileRecord
        {
            DriveFileId = "1pDwjJkyDDB89zBm_LuozvIERT2tR-b-s",
            AccountId = "acc_1",
            AccountEmail = "pilot@gmail.com",
            Name = "PTSC_1963.MP4",
            RelativeFolderPath = "SkyVault Drone Footage/2026/2026-11-21",
            MimeType = "video/mp4",
            SizeBytes = 133_345_663,
            Md5Checksum = "f6dfd3bde7afe5344ef8f10f9234ccee",
            CaptureTimeUtc = syncTimeUtc
        });

        // Startup InitializeAsync must heal stale sync date back to exact Nov 21 15:45:10 capture time
        await db.InitializeAsync();

        var healedFiles = await db.GetActiveCloudFilesAsync();
        var healedClip = Assert.Single(healedFiles);
        Assert.Equal(exactCaptureLocal, healedClip.CaptureTimeUtc.ToLocalTime());

        // Subsequent cloud index replacement (even if Drive reports Dec 3 sync date) must NOT regress to sync date
        await db.ReplaceAccountCloudFilesAsync("acc_1",
        [
            new CloudFileRecord
            {
                DriveFileId = "1pDwjJkyDDB89zBm_LuozvIERT2tR-b-s",
                AccountId = "acc_1",
                AccountEmail = "pilot@gmail.com",
                Name = "PTSC_1963.MP4",
                RelativeFolderPath = "SkyVault Drone Footage/2026/2026-11-21",
                MimeType = "video/mp4",
                SizeBytes = 133_345_663,
                Md5Checksum = "f6dfd3bde7afe5344ef8f10f9234ccee",
                CaptureTimeUtc = syncTimeUtc
            }
        ]);

        var afterReindex = Assert.Single(await db.GetActiveCloudFilesAsync());
        Assert.Equal(exactCaptureLocal, afterReindex.CaptureTimeUtc.ToLocalTime());

        // Verify Timeline grouping after SD card is unplugged (CloudOnly) stays strictly on Nov 21, NOT Dec 3
        var engine = new FootageComparisonEngine();
        var catalog = engine.BuildUnifiedCatalog(localItems: [], cloudFiles: [afterReindex], activeJobs: []);
        var groups = engine.BuildTimelineGroups(catalog, languageCode: "id-ID");

        var singleGroup = Assert.Single(groups);
        Assert.Equal(new DateOnly(2026, 11, 21), singleGroup.Date);
    }

    [Fact]
    public async Task Scanner_ExtractsEmbeddedSrtCaptureTimestamp_WhenVideoFileWasCopiedAndRenamed()
    {
        string folder = Path.Combine(_tempDir, "WatchedLocal");
        Directory.CreateDirectory(folder);

        string mp4 = Path.Combine(folder, "Master_Edit_Clip.MP4");
        string srt = Path.Combine(folder, "Master_Edit_Clip.SRT");

        await File.WriteAllBytesAsync(mp4, new byte[4096]);
        await File.WriteAllTextAsync(srt, """
            1
            00:00:00,000 --> 00:00:01,000
            <font size="28">SrtCnt : 1, DiffTime : 16ms
            2026-11-28 16:42:10.120
            [iso : 100] [shutter : 1/120.0]</font>
            """);

        // Touch filesystem timestamps to Dec 3 (copy date)
        var copyDateUtc = new DateTime(2026, 12, 3, 6, 0, 0, DateTimeKind.Utc);
        File.SetCreationTimeUtc(mp4, copyDateUtc);
        File.SetLastWriteTimeUtc(mp4, copyDateUtc);

        var scanner = new DroneMediaScanner();
        var scanned = await scanner.ScanDirectoryAsync(folder, "WATCH_01", isRemovableDrive: false);

        var clip = Assert.Single(scanned);
        Assert.Equal(new DateTime(2026, 11, 28, 16, 42, 10), clip.CaptureTimeLocal);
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
