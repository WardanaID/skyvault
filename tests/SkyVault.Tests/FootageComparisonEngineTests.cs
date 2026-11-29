using System.Text;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class FootageComparisonEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SkyVaultDatabase _db;

    public FootageComparisonEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SkyVault_CompTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SkyVaultDatabase(Path.Combine(_tempDir, "test.db"));
    }

    [Fact]
    public async Task SameFileNameAfterSdCardFormat_DifferentContent_IsMarkedLocalOnly_NotFalseSynced()
    {
        await _db.InitializeAsync();
        var hashService = new StreamingHashService(_db);

        // Flight B new clip named DJI_0001.MP4 with exact same byte length (32 bytes) as an old clip, but DIFFERENT bytes!
        string newFlightFile = Path.Combine(_tempDir, "DJI_0001.MP4");
        byte[] newBytes = Encoding.ASCII.GetBytes("NEW_FLIGHT_BALI_2026_11_28_VIDEO");
        await File.WriteAllBytesAsync(newFlightFile, newBytes);

        byte[] oldCloudBytes = Encoding.ASCII.GetBytes("OLD_FLIGHT_JAVA_2025_04_10_VIDEO");
        string oldCloudMd5 = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(oldCloudBytes));

        var local = new ScannedLocalFootage
        {
            PrimaryFilePath = newFlightFile,
            FileName = "DJI_0001.MP4",
            BaseName = "DJI_0001",
            SourceRoot = _tempDir,
            VolumeId = "SD_01",
            RelativePath = "DJI_0001.MP4",
            MediaType = FootageMediaType.Video,
            SizeBytes = newBytes.Length,
            LastWriteUtcTicks = File.GetLastWriteTimeUtc(newFlightFile).Ticks,
            CaptureTimeLocal = DateTime.Now
        };
        await hashService.GetOrComputeMd5Async(local);

        var cloudFiles = new List<CloudFileRecord>
        {
            new()
            {
                DriveFileId = "drive_old_01",
                AccountId = "acc_1",
                AccountEmail = "pilot1@gmail.com",
                Name = "DJI_0001.MP4",
                SizeBytes = oldCloudBytes.Length, // Even identical size!
                Md5Checksum = oldCloudMd5,
                MimeType = "video/mp4",
                CaptureTimeUtc = DateTime.UtcNow.AddMonths(-6)
            }
        };

        var engine = new FootageComparisonEngine();
        var catalog = engine.BuildUnifiedCatalog([local], cloudFiles, []);

        Assert.Equal(2, catalog.Count);
        var localCatalogItem = Assert.Single(catalog, c => c.HasLocalSource);
        Assert.Equal(FootageSyncStatus.LocalOnly, localCatalogItem.SyncStatus);
        Assert.False(localCatalogItem.CanFreeUpSpace);

        var cloudCatalogItem = Assert.Single(catalog, c => !c.HasLocalSource);
        Assert.Equal(FootageSyncStatus.CloudOnly, cloudCatalogItem.SyncStatus);
    }

    [Fact]
    public async Task MultiAccountComparison_MatchesRenamedFileOnSecondGoogleAccount()
    {
        await _db.InitializeAsync();
        var hashService = new StreamingHashService(_db);

        string sdClip = Path.Combine(_tempDir, "DJI_0088.MP4");
        byte[] payload = Encoding.UTF8.GetBytes("IDENTICAL_4K_DRONE_STREAM_CONTENT_FOR_VERIFICATION");
        await File.WriteAllBytesAsync(sdClip, payload);

        var local = new ScannedLocalFootage
        {
            PrimaryFilePath = sdClip,
            FileName = "DJI_0088.MP4",
            BaseName = "DJI_0088",
            SourceRoot = _tempDir,
            VolumeId = "SD_02",
            RelativePath = "DJI_0088.MP4",
            MediaType = FootageMediaType.Video,
            SizeBytes = payload.Length,
            LastWriteUtcTicks = File.GetLastWriteTimeUtc(sdClip).Ticks,
            CaptureTimeLocal = new DateTime(2026, 11, 28, 10, 0, 0)
        };

        string computedMd5 = await hashService.GetOrComputeMd5Async(local);

        // Verify SQLite cache hit works when called again
        string cachedMd5 = await hashService.GetOrComputeMd5Async(local);
        Assert.Equal(computedMd5, cachedMd5);

        // Stored on Account #2 with a custom renamed filename in a nested folder
        var cloudFiles = new List<CloudFileRecord>
        {
            new()
            {
                DriveFileId = "drive_acc2_file99",
                AccountId = "acc_2",
                AccountEmail = "backup.vault2@gmail.com",
                Name = "Sunset_Cliff_Master.MP4",
                RelativeFolderPath = "SkyVault Archive/2026/2026-11-28 - Uluwatu",
                SizeBytes = payload.Length,
                Md5Checksum = computedMd5.ToUpperInvariant(),
                MimeType = "video/mp4",
                CaptureTimeUtc = DateTime.UtcNow
            }
        };

        var engine = new FootageComparisonEngine();
        var catalog = engine.BuildUnifiedCatalog([local], cloudFiles, []);

        var merged = Assert.Single(catalog);
        Assert.Equal(FootageSyncStatus.SyncedBoth, merged.SyncStatus);
        Assert.Equal("backup.vault2@gmail.com", merged.CloudAccountEmail);
        Assert.Equal("Uluwatu", merged.SessionLabel);
        Assert.True(merged.CanFreeUpSpace);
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
