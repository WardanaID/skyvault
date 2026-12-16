using Dapper;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
    public async Task<Dictionary<(string VolumeId, string RelativePath), (long SizeBytes, long LastWriteUtcTicks, string Md5Checksum)>> LoadAllHashCacheAsync()
    {
        return await Task.Run(async () =>
        {
            await using var conn = OpenConnection();
            var rows = await conn.QueryAsync<HashCacheRow>(
                "SELECT VolumeId, RelativePath, SizeBytes, LastWriteUtcTicks, Md5Checksum FROM local_hash_cache");

            var dict = new Dictionary<(string, string), (long, long, string)>(
                EqualityComparer<(string, string)>.Create(
                    (a, b) => string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase),
                    x => HashCode.Combine(
                        StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item1),
                        StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2))));

            foreach (var r in rows)
            {
                dict[(r.VolumeId, r.RelativePath)] = (r.SizeBytes, r.LastWriteUtcTicks, r.Md5Checksum);
            }
            return dict;
        });
    }

    public async Task<string?> TryGetCachedMd5Async(string volumeId, string relativePath, long sizeBytes, long lastWriteUtcTicks)
    {
        await using var conn = OpenConnection();
        return await conn.QueryFirstOrDefaultAsync<string?>(
            """
            SELECT Md5Checksum
            FROM local_hash_cache
            WHERE VolumeId = @VolumeId
              AND RelativePath = @RelativePath
              AND SizeBytes = @SizeBytes
              AND LastWriteUtcTicks = @LastWriteUtcTicks
            """,
            new { VolumeId = volumeId, RelativePath = relativePath, SizeBytes = sizeBytes, LastWriteUtcTicks = lastWriteUtcTicks });
    }

    public async Task UpsertCachedMd5Async(string volumeId, string relativePath, long sizeBytes, long lastWriteUtcTicks, string md5Checksum)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO local_hash_cache (VolumeId, RelativePath, SizeBytes, LastWriteUtcTicks, Md5Checksum, UpdatedUtc)
            VALUES (@VolumeId, @RelativePath, @SizeBytes, @LastWriteUtcTicks, @Md5Checksum, @UpdatedUtc)
            ON CONFLICT(VolumeId, RelativePath) DO UPDATE SET
                SizeBytes = excluded.SizeBytes,
                LastWriteUtcTicks = excluded.LastWriteUtcTicks,
                Md5Checksum = excluded.Md5Checksum,
                UpdatedUtc = excluded.UpdatedUtc
            """,
            new
            {
                VolumeId = volumeId,
                RelativePath = relativePath,
                SizeBytes = sizeBytes,
                LastWriteUtcTicks = lastWriteUtcTicks,
                Md5Checksum = md5Checksum.ToLowerInvariant(),
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            });
    }

    private sealed class HashCacheRow
    {
        public string VolumeId { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public long SizeBytes { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string Md5Checksum { get; set; } = "";
    }
}
