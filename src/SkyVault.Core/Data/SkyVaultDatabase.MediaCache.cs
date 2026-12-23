using Dapper;

namespace SkyVault.Core.Data;

public readonly record struct LocalMediaCacheEntry(
    string VolumeId,
    string RelativePath,
    long SizeBytes,
    long LastWriteUtcTicks,
    int Width,
    int Height,
    long DurationMs,
    string? ThumbnailPath);

public sealed partial class SkyVaultDatabase
{
    public async Task<Dictionary<(string VolumeId, string RelativePath), LocalMediaCacheEntry>> LoadAllLocalMediaCacheAsync()
    {
        return await Task.Run(async () =>
        {
            await using var conn = OpenConnection();
            var rows = await conn.QueryAsync<LocalMediaCacheRow>(
                """
                SELECT VolumeId, RelativePath, SizeBytes, LastWriteUtcTicks, Width, Height, DurationMs, ThumbnailPath
                FROM local_media_cache
                """);

            var dict = new Dictionary<(string, string), LocalMediaCacheEntry>(
                EqualityComparer<(string, string)>.Create(
                    (a, b) => string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase),
                    x => HashCode.Combine(
                        StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item1),
                        StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2))));

            foreach (var r in rows)
            {
                dict[(r.VolumeId, r.RelativePath)] = new LocalMediaCacheEntry(
                    r.VolumeId,
                    r.RelativePath,
                    r.SizeBytes,
                    r.LastWriteUtcTicks,
                    r.Width,
                    r.Height,
                    r.DurationMs,
                    r.ThumbnailPath);
            }

            return dict;
        });
    }

    public async Task UpsertLocalMediaCacheBatchAsync(IReadOnlyList<LocalMediaCacheEntry> entries)
    {
        if (entries is null || entries.Count == 0) return;

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();
        string nowIso = DateTime.UtcNow.ToString("O");

        const string sql = """
            INSERT INTO local_media_cache (
                VolumeId, RelativePath, SizeBytes, LastWriteUtcTicks,
                Width, Height, DurationMs, ThumbnailPath, UpdatedUtc
            )
            VALUES (
                @VolumeId, @RelativePath, @SizeBytes, @LastWriteUtcTicks,
                @Width, @Height, @DurationMs, @ThumbnailPath, @UpdatedUtc
            )
            ON CONFLICT(VolumeId, RelativePath) DO UPDATE SET
                SizeBytes = excluded.SizeBytes,
                LastWriteUtcTicks = excluded.LastWriteUtcTicks,
                Width = CASE WHEN excluded.Width > 0 THEN excluded.Width ELSE local_media_cache.Width END,
                Height = CASE WHEN excluded.Height > 0 THEN excluded.Height ELSE local_media_cache.Height END,
                DurationMs = CASE WHEN excluded.DurationMs > 0 THEN excluded.DurationMs ELSE local_media_cache.DurationMs END,
                ThumbnailPath = COALESCE(NULLIF(excluded.ThumbnailPath, ''), local_media_cache.ThumbnailPath),
                UpdatedUtc = excluded.UpdatedUtc
            """;

        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.VolumeId) || string.IsNullOrWhiteSpace(e.RelativePath))
            {
                continue;
            }

            await conn.ExecuteAsync(
                sql,
                new
                {
                    e.VolumeId,
                    e.RelativePath,
                    e.SizeBytes,
                    e.LastWriteUtcTicks,
                    e.Width,
                    e.Height,
                    e.DurationMs,
                    e.ThumbnailPath,
                    UpdatedUtc = nowIso
                },
                transaction: tx);
        }

        await tx.CommitAsync();
    }

    private sealed class LocalMediaCacheRow
    {
        public string VolumeId { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public long SizeBytes { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long DurationMs { get; set; }
        public string? ThumbnailPath { get; set; }
    }
}
