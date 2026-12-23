using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class TimelineVirtualizationAndThumbnailCacheTests : IDisposable
{
    private readonly string _tempRoot;

    public TimelineVirtualizationAndThumbnailCacheTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SkyVaultThumbVirtTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static byte[] CreateMinimalValidJpegBytes(int totalLength = 512)
    {
        byte[] data = new byte[Math.Max(totalLength, ThumbnailCachePathResolver.MinimumValidImageBytes)];
        data[0] = 0xFF;
        data[1] = 0xD8;
        data[2] = 0xFF;
        data[3] = 0xE0;
        data[^2] = 0xFF;
        data[^1] = 0xD9;
        return data;
    }

    [Fact]
    public async Task ThumbnailCachePathResolver_PrefersSourceDriveHiddenCacheAndScannerIgnoresIt()
    {
        string sourceRoot = Path.Combine(_tempRoot, "FootageDrive");
        string appLocalDir = Path.Combine(_tempRoot, "AppLocalThumbs");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(appLocalDir);

        // Put one real media file in sourceRoot
        string realPhoto = Path.Combine(sourceRoot, "DJI_0001.JPG");
        await File.WriteAllBytesAsync(realPhoto, CreateMinimalValidJpegBytes(1024));

        var resolver = new ThumbnailCachePathResolver(appLocalDir);
        string writePath = resolver.GetPreferredWritePath(
            sourceRoot: sourceRoot,
            isRemovableSource: false,
            md5Checksum: null,
            driveFileId: null,
            relativePath: "DJI_0001.JPG",
            fileName: "DJI_0001.JPG",
            sizeBytes: 1024,
            lastWriteUtcTicks: 638700000000000000L);

        string expectedDir = ThumbnailCachePathResolver.GetSourceCacheThumbDir(sourceRoot);
        Assert.StartsWith(expectedDir, writePath, StringComparison.OrdinalIgnoreCase);

        bool written = await ThumbnailCachePathResolver.WriteImageBytesAtomicallyAsync(writePath, CreateMinimalValidJpegBytes());
        Assert.True(written);
        Assert.True(File.Exists(writePath));

        // Verify .skyvault-cache folder is marked Hidden on Windows
        string cacheRoot = Path.Combine(sourceRoot, ThumbnailCachePathResolver.SourceCacheFolderName);
        Assert.True((File.GetAttributes(cacheRoot) & FileAttributes.Hidden) != 0);

        // Verify TryResolveExistingThumbnail finds the portable source-drive thumbnail first
        string? resolved = resolver.TryResolveExistingThumbnail(
            sourceRoot: sourceRoot,
            md5Checksum: null,
            driveFileId: null,
            relativePath: "DJI_0001.JPG",
            fileName: "DJI_0001.JPG",
            sizeBytes: 1024,
            lastWriteUtcTicks: 638700000000000000L);
        Assert.Equal(writePath, resolved);

        // Crucial: DroneMediaScanner MUST ignore .skyvault-cache\thumbs\*.jpg so thumbnails are NEVER indexed as footage!
        var scanner = new DroneMediaScanner();
        var scanned = await scanner.ScanDirectoryAsync(sourceRoot, sourceRoot, isRemovableDrive: false);
        Assert.Single(scanned);
        Assert.Equal("DJI_0001.JPG", scanned[0].FileName);
    }

    [Fact]
    public async Task ThumbnailCachePathResolver_DetectsAndCleansCorruptZeroByteOrGarbageFiles()
    {
        string appLocalDir = Path.Combine(_tempRoot, "AppLocalCorrupt");
        Directory.CreateDirectory(appLocalDir);
        var resolver = new ThumbnailCachePathResolver(appLocalDir);

        string key = ThumbnailCachePathResolver.BuildCacheKey("abc123", null, null, "clip.mp4", 9999, 0);
        string corruptPath = Path.Combine(appLocalDir, $"{key}.jpg");
        await File.WriteAllBytesAsync(corruptPath, []); // 0-byte truncated file

        Assert.True(File.Exists(corruptPath));
        string? resolved = resolver.TryResolveExistingThumbnail(null, "abc123", null, null, "clip.mp4", 9999, 0);
        Assert.Null(resolved);
        Assert.False(File.Exists(corruptPath)); // Auto-cleaned!

        // Also reject garbage non-image bytes even if >= 256 bytes
        byte[] garbage = new byte[512];
        Array.Fill(garbage, (byte)'A');
        await File.WriteAllBytesAsync(corruptPath, garbage);
        Assert.False(ThumbnailCachePathResolver.IsValidCachedThumbnailFile(corruptPath, deleteIfCorrupt: true));
        Assert.False(File.Exists(corruptPath));
    }

    [Fact]
    public void ThumbnailCachePathResolver_SameFilenameInDifferentFoldersProducesDistinctKeys()
    {
        string keyA = ThumbnailCachePathResolver.BuildCacheKey(
            null, null, @"Day1\DJI_0001.MP4", "DJI_0001.MP4", 50_000_000, 638700000000000000L);
        string keyB = ThumbnailCachePathResolver.BuildCacheKey(
            null, null, @"Day2\DJI_0001.MP4", "DJI_0001.MP4", 50_000_000, 638700000000000000L);

        Assert.NotEqual(keyA, keyB);
    }

    [Fact]
    public async Task SkyVaultDatabase_LocalMediaCache_RoundTripsBatchMetadataAndThumbs()
    {
        string dbPath = Path.Combine(_tempRoot, "media_cache_test.db");
        var db = new SkyVaultDatabase(dbPath);
        await db.InitializeAsync();

        var entries = new List<LocalMediaCacheEntry>
        {
            new(@"E:\Footage", @"2026\DJI_0001.MP4", 123_456_789, 638700001000000000L, 3840, 2160, 42_500, @"E:\Footage\.skyvault-cache\thumbs\a.jpg"),
            new(@"E:\Footage", @"2026\DJI_0002.DNG", 24_000_000, 638700002000000000L, 4000, 3000, 0, @"E:\Footage\.skyvault-cache\thumbs\b.jpg")
        };

        await db.UpsertLocalMediaCacheBatchAsync(entries);
        var loaded = await db.LoadAllLocalMediaCacheAsync();

        Assert.Equal(2, loaded.Count);
        Assert.True(loaded.TryGetValue((@"e:\footage", @"2026\dji_0001.mp4"), out var video));
        Assert.Equal(3840, video.Width);
        Assert.Equal(2160, video.Height);
        Assert.Equal(42_500, video.DurationMs);
        Assert.Equal(@"E:\Footage\.skyvault-cache\thumbs\a.jpg", video.ThumbnailPath);
    }

    [Fact]
    public void TimelineRowBuilder_FlattensLargeCatalogWithExactHeightParityAndScrubResolution()
    {
        // Simulate 1,200 clips across 5 dates (including a massive 500-clip shoot day!)
        int[] counts = [500, 300, 250, 149, 1];
        var groups = new List<DateTimelineGroup>(counts.Length);
        var baseDate = new DateOnly(2026, 12, 20);

        for (int g = 0; g < counts.Length; g++)
        {
            var grp = new DateTimelineGroup
            {
                Date = baseDate.AddDays(-g),
                DateHeader = $"Day {g}"
            };
            for (int i = 0; i < counts[g]; i++)
            {
                grp.Items.Add(new UnifiedFootageItem
                {
                    UniqueKey = $"LOCAL::g{g}_i{i}",
                    FileName = $"DJI_{g:D2}_{i:D4}.MP4",
                    MediaType = FootageMediaType.Video
                });
            }
            groups.Add(grp);
        }

        const int columns = 4;
        const double cardHeight = 192.0;

        var projection = TimelineRowBuilder.Build(groups, columns, cardHeight);
        Assert.True(projection.HasRows);
        Assert.Equal(groups.Count, projection.GroupFirstRowIndices.Count);

        // Verify every single clip appears exactly once across flattened card rows
        int totalClipsInRows = projection.Rows.Where(r => !r.IsHeader).Sum(r => r.Items.Count);
        Assert.Equal(1200, totalClipsInRows);

        // Verify total row heights for EVERY group match TimelineScrubberCalculator.ComputeGroupHeight 1:1
        for (int g = 0; g < groups.Count; g++)
        {
            int firstRow = projection.GroupFirstRowIndices[g];
            int rowCount = projection.GroupRowCounts[g];
            double summedHeight = 0.0;
            for (int r = firstRow; r < firstRow + rowCount; r++)
            {
                summedHeight += projection.Rows[r].EstimatedHeightPx;
            }

            double expectedHeight = TimelineScrubberCalculator.ComputeGroupHeight(groups[g].Items.Count, columns, cardHeight);
            Assert.Equal(expectedHeight, summedHeight, precision: 4);
        }

        // Verify scrubbing to the middle of the massive 500-clip first day targets an interior card row (not just header 0)
        var scrubberLayout = TimelineScrubberCalculator.BuildLayout(groups, 1100, 264, 500, "id-ID", cardHeight);
        var midDay0Target = TimelineScrubberCalculator.ResolveAtRatio(scrubberLayout, 0.20);
        Assert.Equal(0, midDay0Target.GroupIndex);

        int resolvedRowIdx = TimelineRowBuilder.ResolveRowIndexForScrubTarget(projection, midDay0Target);
        var resolvedRow = projection.Rows[resolvedRowIdx];
        Assert.False(resolvedRow.IsHeader);
        Assert.Equal(0, resolvedRow.GroupIndex);
        Assert.True(resolvedRow.RowIndexInGroup > 10, $"Expected deep card row inside 500-clip day, got row {resolvedRow.RowIndexInGroup}");

        // Verify round-trip intra-group fraction calculation
        double roundTripFrac = TimelineRowBuilder.ComputeIntraGroupFractionForRow(
            resolvedRow,
            0.5,
            scrubberLayout.GroupSpans[0].HeightPx);
        Assert.InRange(roundTripFrac, 0.20, 0.80);
    }

    [Fact]
    public void UnifiedFootageItem_NotifiesResolutionBadgeAndFormattedDurationWhenMetadataUpdates()
    {
        var item = new UnifiedFootageItem
        {
            FileName = "DJI_0100.MP4",
            MediaType = FootageMediaType.Video
        };

        var changed = new List<string>();
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) changed.Add(e.PropertyName);
        };

        item.Width = 3840;
        item.Height = 2160;
        item.DurationMs = 75_000;

        Assert.Contains(nameof(UnifiedFootageItem.ResolutionBadge), changed);
        Assert.Contains(nameof(UnifiedFootageItem.FormattedDuration), changed);
        Assert.Equal("4K", item.ResolutionBadge);
        Assert.Equal("01:15", item.FormattedDuration);
    }
}
