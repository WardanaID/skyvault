using System.Net;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class FavoritesAndTagsTests
{
    [Fact]
    public void ParseAndResolveTags_NormalizesWhitespaceDeduplicatesAndPreservesExistingCasing()
    {
        var existing = new[] { "Sunset", "Pantai Melasti", "Cinematic" };

        var parsed = FootageLabelEngine.ParseAndResolveTags(
            "  sunset ,  pantai   melasti; Drone   4K , SUNSET ",
            existing);

        Assert.Equal(["Sunset", "Pantai Melasti", "Drone 4K"], parsed);
    }

    [Fact]
    public void BuildTagSuggestions_ExcludesAssignedTagsAndRanksExactPrefixAndUsage()
    {
        var known = new List<TagSummaryItem>
        {
            new() { Name = "Golden Sunset", NormalizedName = "golden sunset", Count = 12 },
            new() { Name = "Sunset", NormalizedName = "sunset", Count = 3 },
            new() { Name = "Sunset Bromo", NormalizedName = "sunset bromo", Count = 5 },
            new() { Name = "Bromo", NormalizedName = "bromo", Count = 9 },
            new() { Name = "AssignedTag", NormalizedName = "assignedtag", Count = 20 }
        };

        var matches = FootageLabelEngine.BuildTagSuggestions(
            "sunset",
            known,
            alreadyAssignedTags: ["assignedtag"]);

        Assert.Equal(["Sunset", "Sunset Bromo", "Golden Sunset"], matches.Select(m => m.Name).ToArray());

        var emptyQueryMatches = FootageLabelEngine.BuildTagSuggestions(
            string.Empty,
            known,
            alreadyAssignedTags: ["Sunset", "assignedtag"]);

        Assert.DoesNotContain(emptyQueryMatches, m => m.Name.Equals("Sunset", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(emptyQueryMatches, m => m.Name.Equals("AssignedTag", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Golden Sunset", emptyQueryMatches[0].Name);
    }

    [Fact]
    public void FilterLabeledCatalog_SupportsAllLabeledFavoritesOnlyTaggedOnlyAndTagFilter()
    {
        var favOnly = new UnifiedFootageItem { UniqueKey = "1", FileName = "DJI_0001.MP4", IsFavorite = true };
        var tagOnly = new UnifiedFootageItem { UniqueKey = "2", FileName = "DJI_0002.MP4" };
        tagOnly.Tags.Add("Bromo");
        var both = new UnifiedFootageItem { UniqueKey = "3", FileName = "DJI_0003.MP4", IsFavorite = true };
        both.Tags.Add("Bromo");
        both.Tags.Add("Sunset");
        var unlabeled = new UnifiedFootageItem { UniqueKey = "4", FileName = "DJI_0004.MP4" };

        var catalog = new[] { favOnly, tagOnly, both, unlabeled };

        Assert.Equal(["1", "2", "3"], FootageLabelEngine.FilterLabeledCatalog(catalog, FavoritesFilterMode.AllLabeled).Select(i => i.UniqueKey).ToArray());
        Assert.Equal(["1", "3"], FootageLabelEngine.FilterLabeledCatalog(catalog, FavoritesFilterMode.FavoritesOnly).Select(i => i.UniqueKey).ToArray());
        Assert.Equal(["2", "3"], FootageLabelEngine.FilterLabeledCatalog(catalog, FavoritesFilterMode.TaggedOnly).Select(i => i.UniqueKey).ToArray());
        Assert.Equal(["2", "3"], FootageLabelEngine.FilterLabeledCatalog(catalog, FavoritesFilterMode.AllLabeled, "bromo").Select(i => i.UniqueKey).ToArray());
        Assert.Equal(["3"], FootageLabelEngine.FilterLabeledCatalog(catalog, FavoritesFilterMode.FavoritesOnly, "bromo").Select(i => i.UniqueKey).ToArray());

        var summaries = FootageLabelEngine.BuildCatalogTagSummaries(catalog);
        Assert.Equal(2, summaries.Count);
        Assert.Equal("Bromo", summaries[0].Name);
        Assert.Equal(2, summaries[0].Count);
        Assert.Equal("Sunset", summaries[1].Name);
        Assert.Equal(1, summaries[1].Count);
    }

    [Fact]
    public void BuildTimelineGroups_SearchQueryMatchesAssignedTags()
    {
        var tagged = new UnifiedFootageItem
        {
            UniqueKey = "A",
            FileName = "DJI_0042.MP4",
            CaptureTimeLocal = new DateTime(2026, 6, 15, 17, 30, 0)
        };
        tagged.Tags.Add("Kawah Ijen");

        var other = new UnifiedFootageItem
        {
            UniqueKey = "B",
            FileName = "DJI_0043.MP4",
            CaptureTimeLocal = new DateTime(2026, 6, 15, 17, 35, 0)
        };

        var engine = new FootageComparisonEngine();
        var groups = engine.BuildTimelineGroups([tagged, other], searchQuery: "ijen");

        Assert.Single(groups);
        Assert.Single(groups[0].Items);
        Assert.Equal("DJI_0042.MP4", groups[0].Items[0].FileName);
    }

    [Fact]
    public async Task Database_PersistsFavoritesAndTagsAcrossLocalToCloudTransitionAndCleansUpWhenCleared()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SkyVaultLabelsTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "skyvault_test.db");

        try
        {
            var db = new SkyVaultDatabase(dbPath);
            await db.InitializeAsync();

            // 1. User favorites & tags a LocalOnly clip on an SD card before upload
            var localItem = new UnifiedFootageItem
            {
                UniqueKey = "LOCAL::E:\\DCIM\\DJI_0100.MP4",
                FileName = "DJI_0100.MP4",
                SizeBytes = 245_000_000,
                Md5Checksum = "abc123def456",
                LocalFilePath = @"E:\DCIM\DJI_0100.MP4",
                SyncStatus = FootageSyncStatus.LocalOnly
            };

            var initialKeys = FootageLabelEngine.BuildIdentityKeys(localItem);
            string? itemId = await db.SaveFootageLabelStateAsync(initialKeys, isFavorite: true, ["Bromo", "Golden Hour"]);
            Assert.False(string.IsNullOrWhiteSpace(itemId));

            var persistedTags = await db.LoadAllPersistedTagSummariesAsync();
            Assert.Equal(2, persistedTags.Count);

            // 2. Later, SD card is freed up and clip exists only in Google Drive (same MD5, new DriveFileId)
            var cloudOnlyItem = new UnifiedFootageItem
            {
                UniqueKey = "CLOUD::drive_file_999",
                FileName = "DJI_0100.MP4",
                SizeBytes = 245_000_000,
                Md5Checksum = "abc123def456",
                CloudMd5Checksum = "abc123def456",
                CloudFileId = "drive_file_999",
                SyncStatus = FootageSyncStatus.CloudOnly
            };

            var snapshots = await db.LoadAllFootageLabelsAsync();
            var newLinks = FootageLabelEngine.HydrateCatalogLabels([cloudOnlyItem], snapshots);
            Assert.True(cloudOnlyItem.IsFavorite);
            Assert.Equal(["Bromo", "Golden Hour"], cloudOnlyItem.Tags.ToArray());
            Assert.Contains(newLinks, l => l.LookupKey == "DRIVE::drive_file_999");

            await db.LinkFootageLabelKeysBatchAsync(newLinks);

            // 3. Even if MD5 is unavailable later, DriveFileId alone restores the favorite & tags
            var driveOnlyProbe = new UnifiedFootageItem
            {
                UniqueKey = "CLOUD::drive_file_999",
                FileName = "DJI_0100.MP4",
                CloudFileId = "drive_file_999"
            };
            var snapshotsAfterLink = await db.LoadAllFootageLabelsAsync();
            FootageLabelEngine.HydrateCatalogLabels([driveOnlyProbe], snapshotsAfterLink);
            Assert.True(driveOnlyProbe.IsFavorite);
            Assert.Equal(["Bromo", "Golden Hour"], driveOnlyProbe.Tags.ToArray());

            // 4. Clearing favorite & all tags on a cloud-linked clip keeps a pending tombstone so Drive sync clears other devices
            var clearKeys = FootageLabelEngine.BuildIdentityKeys(driveOnlyProbe);
            string? tombstoneId = await db.SaveFootageLabelStateAsync(clearKeys, isFavorite: false, []);
            Assert.False(string.IsNullOrWhiteSpace(tombstoneId));

            var remainingActiveSnapshots = await db.LoadAllFootageLabelsAsync();
            Assert.Empty(remainingActiveSnapshots);
            var tombstoneSnapshots = await db.LoadAllFootageLabelsAsync(includeTombstones: true);
            Assert.Single(tombstoneSnapshots);
            Assert.False(tombstoneSnapshots[0].IsFavorite);
            Assert.Empty(tombstoneSnapshots[0].Tags);
            Assert.True(tombstoneSnapshots[0].PendingCloudSync);

            var remainingTags = await db.LoadAllPersistedTagSummariesAsync();
            Assert.Empty(remainingTags);

            // Purely local clip (no Drive ID) is deleted completely when cleared
            var localOnlyClear = new UnifiedFootageItem
            {
                UniqueKey = "LOCAL::D:\\Clips\\DJI_0200.MP4",
                FileName = "DJI_0200.MP4",
                SizeBytes = 10_000_000,
                LocalFilePath = @"D:\Clips\DJI_0200.MP4"
            };
            var localOnlyKeys = FootageLabelEngine.BuildIdentityKeys(localOnlyClear);
            Assert.NotNull(await db.SaveFootageLabelStateAsync(localOnlyKeys, isFavorite: true, ["Test"]));
            Assert.Null(await db.SaveFootageLabelStateAsync(localOnlyKeys, isFavorite: false, []));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DrivePropertiesCodec_Enforces124ByteUtf8LimitEscapesSpecialCharsAndRoundTripsMultiChunkTags()
    {
        var tags = new List<string>
        {
            "Pantai|Melasti\\Bali",
            "Sunset 🌅 Gunung Bromo",
            "Cinematic Drone 4K60",
            "Client Project Alpha 2026",
            "Golden Hour Panorama Shot",
            "Aerial Orbit Hyperlapse",
            "Low Altitude River Flythrough",
            "Mountain Ridge Clouds"
        };
        var ts = new DateTime(2026, 12, 15, 5, 30, 45, 123, DateTimeKind.Utc);

        var (props, writtenChunks) = FootageLabelEngine.EncodeDrivePropertiesPatch(
            isFavorite: true,
            tags: tags,
            updatedUtc: ts,
            previousCloudTagChunks: 5);

        Assert.True(writtenChunks >= 2);
        Assert.Equal("1", props[FootageLabelEngine.DrivePropMarkerKey]);
        Assert.Equal("1", props[FootageLabelEngine.DrivePropFavoriteKey]);

        // Every non-null key+value entry MUST respect Google Drive API v3's 124-byte UTF-8 limit
        foreach (var (key, value) in props)
        {
            if (value is null) continue;
            int totalBytes = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
            Assert.True(totalBytes <= FootageLabelEngine.MaxDrivePropertyEntryUtf8Bytes,
                $"Property '{key}' exceeded 124 UTF-8 bytes ({totalBytes} bytes)");
        }

        // Old unused chunks beyond writtenChunks must be explicitly null so Drive PATCH deletes them
        for (int i = writtenChunks; i < 5; i++)
        {
            string key = $"{FootageLabelEngine.DrivePropTagChunkPrefix}{i}";
            Assert.True(props.ContainsKey(key));
            Assert.Null(props[key]);
        }

        // Simulate Google Drive storing only non-null properties and returning JSON
        var storedProps = props.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!);
        string fakeDriveFileJson = JsonSerializer.Serialize(new
        {
            id = "1ValidDriveFileId12345",
            name = "DJI_0042.MP4",
            size = "123456789",
            md5Checksum = "deadbeef1234",
            properties = storedProps
        });

        using var doc = JsonDocument.Parse(fakeDriveFileJson);
        var parsed = FootageLabelEngine.ParseCloudFileLabelMetadata(
            doc.RootElement,
            "1ValidDriveFileId12345",
            "acc_1",
            "DJI_0042.MP4",
            123456789,
            "deadbeef1234");

        Assert.True(parsed.HasSkyVaultLabelState);
        Assert.True(parsed.IsFavorite);
        Assert.Equal(tags, parsed.Tags);
        Assert.Equal(writtenChunks, parsed.RawTagChunkCount);
        Assert.Equal(
            new DateTimeOffset(ts).ToUnixTimeMilliseconds(),
            new DateTimeOffset(parsed.UpdatedUtc).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void BuildCreateFileMetadataJson_EmbedsInitialFavoriteAndTagsInPublicProperties()
    {
        var initialProps = FootageLabelEngine.EncodeInitialDrivePropertiesForCreate(
            isFavorite: true,
            tags: ["Bromo", "Sunset"],
            updatedUtc: new DateTime(2026, 12, 15, 4, 0, 0, DateTimeKind.Utc));

        string json = DriveResumableUploadEngine.BuildCreateFileMetadataJson(
            "DJI_0099.MP4",
            "1FolderId12345",
            new DateTime(2026, 12, 15, 11, 0, 0, DateTimeKind.Local),
            initialProps);

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("properties", out var propsEl));
        Assert.Equal("1", propsEl.GetProperty("sv_lbl").GetString());
        Assert.Equal("1", propsEl.GetProperty("sv_fav").GetString());
        Assert.Equal("Bromo|Sunset", propsEl.GetProperty("sv_t0").GetString());
    }

    [Fact]
    public async Task CloudLabelSync_EndToEndAcrossTwoDevices_PushesPullsResolvesConflictsAndPropagatesTombstones()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SkyVaultCloudSyncTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var dbDeviceA = new SkyVaultDatabase(Path.Combine(tempDir, "deviceA.db"));
            var dbDeviceB = new SkyVaultDatabase(Path.Combine(tempDir, "deviceB.db"));
            await dbDeviceA.InitializeAsync();
            await dbDeviceB.InitializeAsync();

            const string driveId = "1DriveClipSyncAlpha999";
            const string md5 = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4";
            var cloudFile = new CloudFileRecord
            {
                DriveFileId = driveId,
                AccountId = "acc_shared",
                AccountEmail = "pilot@gmail.com",
                Name = "DJI_0777.MP4",
                RelativeFolderPath = "SkyVault Drone Footage/2026/2026-12-15",
                MimeType = "video/mp4",
                SizeBytes = 42_000_000,
                Md5Checksum = md5,
                CaptureTimeUtc = new DateTime(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc)
            };
            await dbDeviceA.UpsertCloudFileAsync(cloudFile);
            await dbDeviceB.UpsertCloudFileAsync(cloudFile);

            // In-memory simulated Google Drive properties store shared between Device A and Device B
            var drivePropertiesStore = new Dictionary<string, string>(StringComparer.Ordinal);
            int patchRequestCount = 0;

            var mockHandler = new InlineHttpMessageHandler(async (req, ct) =>
            {
                string url = req.RequestUri!.ToString();

                if (req.Method == HttpMethod.Patch && url.Contains($"/drive/v3/files/{driveId}", StringComparison.Ordinal))
                {
                    patchRequestCount++;
                    string body = await req.Content!.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("properties", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in pEl.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.Null)
                            {
                                drivePropertiesStore.Remove(prop.Name);
                            }
                            else if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                drivePropertiesStore[prop.Name] = prop.Value.GetString()!;
                            }
                        }
                    }

                    string respJson = JsonSerializer.Serialize(new { id = driveId, properties = drivePropertiesStore });
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(respJson, Encoding.UTF8, "application/json")
                    };
                }

                if (req.Method == HttpMethod.Get && url.Contains("/drive/v3/files?q=", StringComparison.Ordinal))
                {
                    var files = drivePropertiesStore.TryGetValue("sv_lbl", out var m) && m == "1"
                        ? new object[]
                        {
                            new
                            {
                                id = driveId,
                                name = cloudFile.Name,
                                size = cloudFile.SizeBytes.ToString(),
                                md5Checksum = md5,
                                properties = new Dictionary<string, string>(drivePropertiesStore)
                            }
                        }
                        : [];

                    string respJson = JsonSerializer.Serialize(new { files });
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(respJson, Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var engineA = new DriveResumableUploadEngine(dbDeviceA, mockHandler, (_, _) => Task.CompletedTask);
            var engineB = new DriveResumableUploadEngine(dbDeviceB, mockHandler, (_, _) => Task.CompletedTask);
            static Task<string> FakeToken(bool _, CancellationToken __) => Task.FromResult("mock_access_token");

            // 1. Device A favorites & adds 2 tags at t1 -> pushes to Google Drive
            var t1 = new DateTime(2026, 12, 15, 5, 0, 0, DateTimeKind.Utc);
            await dbDeviceA.SaveFootageLabelStateAsync(
                [$"DRIVE::{driveId}", $"MD5::{md5}"],
                isFavorite: true,
                ["Bromo", "Sunset"],
                updatedUtc: t1,
                markPendingCloudSync: true);

            int pushedA = await engineA.PushPendingLabelsForAccountDirectAsync("acc_shared", FakeToken);
            Assert.Equal(1, pushedA);
            Assert.Equal("1", drivePropertiesStore["sv_fav"]);
            Assert.Equal("Bromo|Sunset", drivePropertiesStore["sv_t0"]);

            // 2. Device B (fresh PC with same Google account) pulls cloud labels -> gets Favorite + 2 tags!
            bool changedB = await engineB.PullAccountCloudLabelsDirectAsync("acc_shared", FakeToken);
            Assert.True(changedB);

            var labelsB = await dbDeviceB.LoadAllFootageLabelsAsync();
            Assert.Single(labelsB);
            Assert.True(labelsB[0].IsFavorite);
            Assert.Equal(["Bromo", "Sunset"], labelsB[0].Tags);
            Assert.False(labelsB[0].PendingCloudSync);

            // 3. Device B unfavorites & removes all tags at t2 > t1 -> pushes tombstone to Drive
            var t2 = t1.AddMinutes(5);
            await dbDeviceB.SaveFootageLabelStateAsync(
                [$"DRIVE::{driveId}", $"MD5::{md5}"],
                isFavorite: false,
                [],
                updatedUtc: t2,
                markPendingCloudSync: true);

            int pushedB = await engineB.PushPendingLabelsForAccountDirectAsync("acc_shared", FakeToken);
            Assert.Equal(1, pushedB);
            Assert.Equal("0", drivePropertiesStore["sv_fav"]);
            Assert.False(drivePropertiesStore.ContainsKey("sv_t0")); // Deleted via JSON null!

            // 4. Device A pulls cloud labels -> tombstone (t2 > t1) clears Device A's favorite & tags!
            bool changedA = await engineA.PullAccountCloudLabelsDirectAsync("acc_shared", FakeToken);
            Assert.True(changedA);

            var activeLabelsA = await dbDeviceA.LoadAllFootageLabelsAsync();
            Assert.Empty(activeLabelsA);

            // Hydrating an in-memory catalog item on Device A resets its Favorite & Tags cleanly
            var itemInMemoryA = new UnifiedFootageItem
            {
                UniqueKey = $"CLOUD::{driveId}",
                CloudFileId = driveId,
                Md5Checksum = md5,
                IsFavorite = true
            };
            itemInMemoryA.Tags.Add("Bromo");

            var allWithTombstonesA = await dbDeviceA.LoadAllFootageLabelsAsync(includeTombstones: true);
            FootageLabelEngine.HydrateCatalogLabels([itemInMemoryA], allWithTombstonesA, resetUnmatchedItems: true);
            Assert.False(itemInMemoryA.IsFavorite);
            Assert.Empty(itemInMemoryA.Tags);
            Assert.Equal(2, patchRequestCount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class InlineHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
