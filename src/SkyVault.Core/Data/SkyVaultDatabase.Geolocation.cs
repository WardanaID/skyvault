using Dapper;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
    public async Task<Dictionary<string, string>> LoadAllGeocodeCacheAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string GridKey, string LocationName)>(
            "SELECT GridKey, LocationName FROM geocode_cache WHERE LocationName <> ''");

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gridKey, locationName) in rows)
        {
            if (!string.IsNullOrWhiteSpace(gridKey) && !string.IsNullOrWhiteSpace(locationName))
            {
                dict[gridKey] = locationName;
            }
        }
        return dict;
    }

    public async Task UpsertGeocodeCacheAsync(string gridKey, double latitude, double longitude, string locationName)
    {
        if (string.IsNullOrWhiteSpace(gridKey) || string.IsNullOrWhiteSpace(locationName)) return;

        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO geocode_cache (GridKey, Latitude, Longitude, LocationName, UpdatedUtc)
            VALUES (@GridKey, @Latitude, @Longitude, @LocationName, @UpdatedUtc)
            ON CONFLICT(GridKey) DO UPDATE SET
                Latitude = excluded.Latitude,
                Longitude = excluded.Longitude,
                LocationName = excluded.LocationName,
                UpdatedUtc = excluded.UpdatedUtc
            """,
            new
            {
                GridKey = gridKey,
                Latitude = latitude,
                Longitude = longitude,
                LocationName = locationName.Trim(),
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            });
    }

    public async Task<Dictionary<string, (double Latitude, double Longitude, string LocationName)>> LoadAllFootageGeoCacheAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string CacheKey, double Latitude, double Longitude, string LocationName)>(
            "SELECT CacheKey, Latitude, Longitude, LocationName FROM footage_geo_cache");

        var dict = new Dictionary<string, (double Latitude, double Longitude, string LocationName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.CacheKey))
            {
                dict[row.CacheKey] = (row.Latitude, row.Longitude, row.LocationName ?? string.Empty);
            }
        }
        return dict;
    }

    public async Task UpsertFootageGeoBatchAsync(
        IEnumerable<(string CacheKey, double Latitude, double Longitude, string LocationName)> entries)
    {
        var list = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.CacheKey))
            .GroupBy(e => e.CacheKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        if (list.Count == 0) return;

        string nowUtc = DateTime.UtcNow.ToString("O");
        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        foreach (var entry in list)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_geo_cache (CacheKey, Latitude, Longitude, LocationName, UpdatedUtc)
                VALUES (@CacheKey, @Latitude, @Longitude, @LocationName, @UpdatedUtc)
                ON CONFLICT(CacheKey) DO UPDATE SET
                    Latitude = excluded.Latitude,
                    Longitude = excluded.Longitude,
                    LocationName = CASE WHEN excluded.LocationName <> '' THEN excluded.LocationName ELSE footage_geo_cache.LocationName END,
                    UpdatedUtc = excluded.UpdatedUtc
                """,
                new
                {
                    CacheKey = entry.CacheKey,
                    entry.Latitude,
                    entry.Longitude,
                    LocationName = (entry.LocationName ?? string.Empty).Trim(),
                    UpdatedUtc = nowUtc
                },
                tx);
        }

        await tx.CommitAsync();
    }
}
