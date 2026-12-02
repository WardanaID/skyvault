using System.Net;
using System.Text;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class GeolocationAndTimelineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SkyVaultDatabase _db;

    public GeolocationAndTimelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SkyVault_GeoTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SkyVaultDatabase(Path.Combine(_tempDir, "geo_test.db"));
    }

    [Fact]
    public void FormatConciseLocation_FormatsNominatimAndBigDataCloudAdminNamesCleanly()
    {
        const string bangkaJson = """
            {
              "address": {
                "town": "Sungailiat",
                "county": "Bangka",
                "state": "Kepulauan Bangka Belitung",
                "country": "Indonesia"
              }
            }
            """;
        Assert.Equal(
            "Sungailiat, Bangka, Kepulauan Bangka Belitung",
            ReverseGeocodingService.FormatConciseLocationFromNominatimJson(bangkaJson));

        const string baliJson = """
            {
              "address": {
                "suburb": "Kuta Selatan",
                "county": "Badung",
                "state": "Bali",
                "country": "Indonesia"
              }
            }
            """;
        Assert.Equal(
            "Kuta Selatan, Badung, Bali",
            ReverseGeocodingService.FormatConciseLocationFromNominatimJson(baliJson));

        const string jakartaDupJson = """
            {
              "address": {
                "city_district": "Kemayoran",
                "city": "Jakarta Pusat",
                "state": "Daerah Khusus Ibukota Jakarta"
              }
            }
            """;
        Assert.Equal(
            "Kemayoran, Jakarta Pusat, DKI Jakarta",
            ReverseGeocodingService.FormatConciseLocationFromNominatimJson(jakartaDupJson));

        const string prefixDedupJson = """
            {
              "address": {
                "town": "Pangkalpinang",
                "city": "Kota Pangkalpinang",
                "state": "Kepulauan Bangka Belitung"
              }
            }
            """;
        Assert.Equal(
            "Kota Pangkalpinang, Kepulauan Bangka Belitung",
            ReverseGeocodingService.FormatConciseLocationFromNominatimJson(prefixDedupJson));

        const string bdcJson = """
            {
              "locality": "Sungailiat",
              "city": "Sungailiat",
              "principalSubdivision": "Kepulauan Bangka Belitung",
              "countryName": "Indonesia"
            }
            """;
        Assert.Equal(
            "Sungailiat, Kepulauan Bangka Belitung",
            ReverseGeocodingService.FormatConciseLocationFromBigDataCloudJson(bdcJson));
    }

    [Fact]
    public async Task ReverseGeocodingService_DeduplicatesSameGridCellRequests_AndPersistsInSqlite()
    {
        await _db.InitializeAsync();
        int httpCalls = 0;

        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref httpCalls);
            const string json = """
                {
                  "address": {
                    "town": "Sungailiat",
                    "county": "Bangka",
                    "state": "Kepulauan Bangka Belitung"
                  }
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var geocoder = new ReverseGeocodingService(_db, handler);

        // 10 nearby drone coordinates inside the same ~1.1 km grid cell (-1.87, 106.16)
        string? first = null;
        for (int i = 0; i < 10; i++)
        {
            double lat = -1.8680 - (i * 0.0003);
            double lon = 106.1580 + (i * 0.0003);
            string? resolved = await geocoder.ResolveLocationAsync(lat, lon);
            first ??= resolved;
            Assert.Equal("Sungailiat, Bangka, Kepulauan Bangka Belitung", resolved);
        }

        Assert.Equal(1, httpCalls);

        // New service instance on same DB loads from SQLite without firing any HTTP request
        var offlineGeocoder = new ReverseGeocodingService(_db, new StubHttpHandler(_ =>
            throw new InvalidOperationException("HTTP call should not happen on cache hit!")));

        await offlineGeocoder.EnsureCacheLoadedAsync();
        Assert.Equal(
            "Sungailiat, Bangka, Kepulauan Bangka Belitung",
            offlineGeocoder.TryGetCachedLocation(-1.869958, 106.163147));

        string? fromDb = await offlineGeocoder.ResolveLocationAsync(-1.869958, 106.163147);
        Assert.Equal("Sungailiat, Bangka, Kepulauan Bangka Belitung", fromDb);

        // Also test footage_geo_cache batch upsert & reload
        await _db.UpsertFootageGeoBatchAsync([
            ("DRIVE::file_01", -1.869958, 106.163147, "Sungailiat, Bangka, Kepulauan Bangka Belitung")
        ]);
        var geoMap = await _db.LoadAllFootageGeoCacheAsync();
        Assert.True(geoMap.TryGetValue("DRIVE::file_01", out var entry));
        Assert.Equal("Sungailiat, Bangka, Kepulauan Bangka Belitung", entry.LocationName);
    }

    [Fact]
    public void TimelineGrouping_IconSyncStatus_LocationPropagation_AndLocationSearchWorkTogether()
    {
        var videoSynced = new UnifiedFootageItem
        {
            UniqueKey = "v1",
            FileName = "PTSC_1569.MP4",
            MediaType = FootageMediaType.Video,
            CaptureTimeLocal = new DateTime(2026, 11, 29, 10, 15, 0),
            LocalSrtPath = @"F:\ATOM_001\DCIM\PTSC_1569.SRT",
            SyncStatus = FootageSyncStatus.SyncedBoth,
            Latitude = -1.869958,
            Longitude = 106.163147,
            LocationName = "Sungailiat, Bangka, Kepulauan Bangka Belitung"
        };

        // Sibling photo without .SRT taken 25 minutes later on the same date
        var photoSameFlight = new UnifiedFootageItem
        {
            UniqueKey = "p1",
            FileName = "PTSC_1570.JPG",
            MediaType = FootageMediaType.Photo,
            CaptureTimeLocal = new DateTime(2026, 11, 29, 10, 40, 0),
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        // Clip on a different date and different province
        var clipBali = new UnifiedFootageItem
        {
            UniqueKey = "v2",
            FileName = "DJI_0042.MP4",
            MediaType = FootageMediaType.Video,
            CaptureTimeLocal = new DateTime(2026, 11, 28, 16, 0, 0),
            LocalSrtPath = @"F:\DCIM\DJI_0042.SRT",
            SyncStatus = FootageSyncStatus.LocalOnly,
            Latitude = -8.8481,
            Longitude = 115.1602,
            LocationName = "Kuta Selatan, Badung, Bali"
        };

        var catalog = new List<UnifiedFootageItem> { videoSynced, photoSameFlight, clipBali };
        FootageComparisonEngine.PropagateSameFlightLocations(catalog);

        Assert.Equal("Sungailiat, Bangka, Kepulauan Bangka Belitung", photoSameFlight.LocationName);

        var engine = new FootageComparisonEngine();

        var allGroups = engine.BuildTimelineGroups(catalog, languageCode: "id-ID");
        Assert.Equal(2, allGroups.Count);

        var bangkaGroup = allGroups[0];
        Assert.Equal("2 klip", bangkaGroup.ClipCountText);
        Assert.Equal(FootageSyncStatus.SyncedBoth, bangkaGroup.GroupSyncStatus);
        Assert.Equal("Sungailiat, Bangka, Kepulauan Bangka Belitung", bangkaGroup.LocationSummary);
        Assert.Equal("Semua 2 klip tersinkron di Cloud", bangkaGroup.SyncTooltipText);
        Assert.True(bangkaGroup.HasLocation);

        var baliGroup = allGroups[1];
        Assert.Equal("1 klip", baliGroup.ClipCountText);
        Assert.Equal(FootageSyncStatus.LocalOnly, baliGroup.GroupSyncStatus);
        Assert.Equal("0 di Cloud, 1 belum upload", baliGroup.SyncTooltipText);

        // Location search query matches both Sungailiat video and inherited sibling photo
        var searchBangka = engine.BuildTimelineGroups(catalog, searchQuery: "Sungailiat Bangka", languageCode: "id-ID");
        var matchedGroup = Assert.Single(searchBangka);
        Assert.Equal(2, matchedGroup.Items.Count);

        var searchBali = engine.BuildTimelineGroups(catalog, searchQuery: "Badung", languageCode: "en-US");
        var baliMatched = Assert.Single(searchBali);
        Assert.Equal("1 clip", baliMatched.ClipCountText);
        Assert.Single(baliMatched.Items);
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
