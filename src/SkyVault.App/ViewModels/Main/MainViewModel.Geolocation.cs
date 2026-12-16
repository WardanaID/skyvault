using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private static List<string> BuildFootageGeoKeys(UnifiedFootageItem item)
    {
        var keys = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(item.CloudFileId))
        {
            keys.Add($"DRIVE::{item.CloudFileId}");
        }
        if (!string.IsNullOrWhiteSpace(item.Md5Checksum))
        {
            keys.Add($"MD5::{item.Md5Checksum.ToLowerInvariant()}");
        }
        if (!string.IsNullOrWhiteSpace(item.CloudMd5Checksum) &&
            !string.Equals(item.CloudMd5Checksum, item.Md5Checksum, StringComparison.OrdinalIgnoreCase))
        {
            keys.Add($"MD5::{item.CloudMd5Checksum.ToLowerInvariant()}");
        }
        if (!string.IsNullOrWhiteSpace(item.LocalSrtPath))
        {
            keys.Add($"LOCAL::{item.LocalSrtPath}");
        }
        return keys;
    }

    private List<(string CacheKey, double Latitude, double Longitude, string LocationName)> HydrateCachedAndLocalLocations(
        IList<UnifiedFootageItem> catalog,
        IReadOnlyDictionary<string, (double Latitude, double Longitude, string LocationName)> footageGeoMap)
    {
        var entriesToPersist = new List<(string CacheKey, double Latitude, double Longitude, string LocationName)>();

        foreach (var item in catalog)
        {
            bool foundInFootageCache = false;
            foreach (var key in BuildFootageGeoKeys(item))
            {
                if (footageGeoMap.TryGetValue(key, out var cachedGeo))
                {
                    item.Latitude = cachedGeo.Latitude;
                    item.Longitude = cachedGeo.Longitude;
                    if (!string.IsNullOrWhiteSpace(cachedGeo.LocationName))
                    {
                        item.LocationName = cachedGeo.LocationName;
                    }
                    foundInFootageCache = true;
                    break;
                }
            }

            if (!item.Latitude.HasValue || !item.Longitude.HasValue)
            {
                string? srtPath = !string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath)
                    ? item.LocalSrtPath
                    : CloudStreams.TryGetCachedCompanionSrtPath(item.CloudFileId);

                if (!string.IsNullOrWhiteSpace(srtPath))
                {
                    var gps = SrtParser.TryExtractRepresentativeGpsFromFile(srtPath);
                    if (gps.HasValue)
                    {
                        item.Latitude = gps.Value.Latitude;
                        item.Longitude = gps.Value.Longitude;
                    }
                }
            }

            if (item.Latitude.HasValue && item.Longitude.HasValue && string.IsNullOrWhiteSpace(item.LocationName))
            {
                string? cachedLocation = GeocodingService.TryGetCachedLocation(item.Latitude.Value, item.Longitude.Value);
                if (!string.IsNullOrWhiteSpace(cachedLocation))
                {
                    item.LocationName = cachedLocation;
                    foreach (var key in BuildFootageGeoKeys(item))
                    {
                        if (!footageGeoMap.TryGetValue(key, out var existing) || string.IsNullOrWhiteSpace(existing.LocationName))
                        {
                            entriesToPersist.Add((key, item.Latitude.Value, item.Longitude.Value, cachedLocation));
                        }
                    }
                }
            }
            else if (foundInFootageCache && item.Latitude.HasValue && item.Longitude.HasValue && !string.IsNullOrWhiteSpace(item.LocationName))
            {
                foreach (var key in BuildFootageGeoKeys(item))
                {
                    if (!footageGeoMap.ContainsKey(key))
                    {
                        entriesToPersist.Add((key, item.Latitude.Value, item.Longitude.Value, item.LocationName));
                    }
                }
            }
        }

        FootageComparisonEngine.PropagateSameFlightLocations(catalog);
        return entriesToPersist;
    }

    private async Task EnrichMissingLocationsInBackgroundAsync(
        IReadOnlyList<UnifiedFootageItem> catalogSnapshot,
        CancellationToken scanToken)
    {
        try
        {
            await GeocodingService.EnsureCacheLoadedAsync().ConfigureAwait(false);

            var pendingCoordsLock = new object();
            var itemsWithCoords = new List<(UnifiedFootageItem Item, double Lat, double Lon, bool NewlyDownloaded)>();

            foreach (var item in catalogSnapshot)
            {
                if (item.Latitude.HasValue && item.Longitude.HasValue && string.IsNullOrWhiteSpace(item.LocationName))
                {
                    itemsWithCoords.Add((item, item.Latitude.Value, item.Longitude.Value, false));
                }
            }

            var itemsNeedingCloudSrt = catalogSnapshot
                .Where(x => x.CloudHasCompanionSrt &&
                            !x.Latitude.HasValue &&
                            string.IsNullOrWhiteSpace(x.LocalSrtPath) &&
                            !string.IsNullOrWhiteSpace(x.CloudFileId))
                .ToList();

            if (itemsNeedingCloudSrt.Count > 0)
            {
                RunOnUi(() => IsIndexingFlightCoordinates = true);
                var accountsSnapshot = await Database.GetAccountsAsync().ConfigureAwait(false);
                await Parallel.ForEachAsync(
                    itemsNeedingCloudSrt,
                    new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = scanToken },
                    async (cloudItem, innerCt) =>
                    {
                        var acc = accountsSnapshot.FirstOrDefault(a => a.AccountId == cloudItem.CloudAccountId)
                                  ?? accountsSnapshot.FirstOrDefault(a => string.Equals(a.Email, cloudItem.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                                  ?? accountsSnapshot.FirstOrDefault();
                        if (acc is null) return;

                        string? srtPath = await CloudStreams.TryFetchCompanionSrtAsync(
                            acc,
                            cloudItem.CloudFileId!,
                            cloudItem.BaseName,
                            innerCt).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(srtPath)) return;

                        var gps = SrtParser.TryExtractRepresentativeGpsFromFile(srtPath);
                        if (gps.HasValue)
                        {
                            lock (pendingCoordsLock)
                            {
                                itemsWithCoords.Add((cloudItem, gps.Value.Latitude, gps.Value.Longitude, true));
                            }
                        }
                    }).ConfigureAwait(false);
            }

            if (scanToken.IsCancellationRequested || itemsWithCoords.Count == 0)
            {
                return;
            }

            var newlyDownloadedList = itemsWithCoords.Where(x => x.NewlyDownloaded).ToList();
            var rawDownloadedEntries = newlyDownloadedList
                .SelectMany(x => BuildFootageGeoKeys(x.Item).Select(k => (k, x.Lat, x.Lon, string.Empty)))
                .ToList();
            if (rawDownloadedEntries.Count > 0)
            {
                await Database.UpsertFootageGeoBatchAsync(rawDownloadedEntries).ConfigureAwait(false);

                // Publish newly discovered cloud GPS coordinates immediately so Flight Map pins appear without waiting for rate-limited reverse geocoding
                RunOnUi(() =>
                {
                    if (scanToken.IsCancellationRequested) return;
                    foreach (var entry in newlyDownloadedList)
                    {
                        entry.Item.Latitude = entry.Lat;
                        entry.Item.Longitude = entry.Lon;
                    }
                    CatalogUpdated?.Invoke(this, EventArgs.Empty);
                });
            }

            var gridGroups = itemsWithCoords
                .GroupBy(x => ReverseGeocodingService.BuildGridKey(x.Lat, x.Lon), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var grp in gridGroups)
            {
                if (scanToken.IsCancellationRequested) break;

                var rep = grp.First();
                string? locationName = await GeocodingService.ResolveLocationAsync(rep.Lat, rep.Lon, scanToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(locationName))
                {
                    continue;
                }

                var geoEntries = grp
                    .SelectMany(x => BuildFootageGeoKeys(x.Item).Select(k => (k, x.Lat, x.Lon, locationName)))
                    .ToList();

                if (geoEntries.Count > 0)
                {
                    await Database.UpsertFootageGeoBatchAsync(geoEntries).ConfigureAwait(false);
                }

                var resolvedGroupItems = grp.ToList();
                RunOnUi(() =>
                {
                    if (scanToken.IsCancellationRequested) return;

                    foreach (var entry in resolvedGroupItems)
                    {
                        entry.Item.Latitude = entry.Lat;
                        entry.Item.Longitude = entry.Lon;
                        entry.Item.LocationName = locationName;
                    }

                    FootageComparisonEngine.PropagateSameFlightLocations(_masterCatalog);

                    if (!string.IsNullOrWhiteSpace(SearchQuery))
                    {
                        RebuildFilteredGroupsOnUi();
                    }
                    else
                    {
                        RefreshTimelineGroupMetadataOnUi();
                        CatalogUpdated?.Invoke(this, EventArgs.Empty);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("Geolocation", $"Background reverse-geocoding terhenti: {ex.Message}");
        }
        finally
        {
            RunOnUi(() => IsIndexingFlightCoordinates = false);
        }
    }
}
