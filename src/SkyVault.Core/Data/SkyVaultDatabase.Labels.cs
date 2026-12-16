using Dapper;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
    public async Task<List<FootageLabelSnapshot>> LoadAllFootageLabelsAsync(bool includeTombstones = false)
    {
        await using var conn = OpenConnection();

        var itemRows = (await conn.QueryAsync<(string ItemId, long IsFavorite, string UpdatedUtc, long PendingCloudSync, long CloudTagChunks)>(
                "SELECT ItemId, IsFavorite, UpdatedUtc, PendingCloudSync, CloudTagChunks FROM footage_labels"))
            .ToList();

        if (itemRows.Count == 0)
        {
            return [];
        }

        var map = new Dictionary<string, FootageLabelSnapshot>(StringComparer.Ordinal);
        foreach (var (itemId, isFav, updatedUtcStr, pendingSync, cloudChunks) in itemRows)
        {
            if (string.IsNullOrWhiteSpace(itemId)) continue;
            map[itemId] = new FootageLabelSnapshot
            {
                ItemId = itemId,
                IsFavorite = isFav != 0,
                UpdatedUtc = TryParseIsoUtc(updatedUtcStr, out var dt) ? dt : DateTime.UnixEpoch,
                PendingCloudSync = pendingSync != 0,
                CloudTagChunks = (int)Math.Max(0, cloudChunks)
            };
        }

        var keyRows = await conn.QueryAsync<(string LookupKey, string ItemId)>(
            "SELECT LookupKey, ItemId FROM footage_label_keys");
        foreach (var (lookupKey, itemId) in keyRows)
        {
            if (!string.IsNullOrWhiteSpace(lookupKey) && map.TryGetValue(itemId, out var snap))
            {
                snap.LookupKeys.Add(lookupKey);
            }
        }

        var tagRows = await conn.QueryAsync<(string ItemId, string TagName)>(
            "SELECT ItemId, TagName FROM footage_tags ORDER BY CreatedUtc ASC, TagName ASC");
        foreach (var (itemId, tagName) in tagRows)
        {
            if (!string.IsNullOrWhiteSpace(tagName) && map.TryGetValue(itemId, out var snap))
            {
                if (!snap.Tags.Any(t => string.Equals(t, tagName, StringComparison.OrdinalIgnoreCase)))
                {
                    snap.Tags.Add(tagName);
                }
            }
        }

        return includeTombstones
            ? map.Values.ToList()
            : map.Values.Where(s => s.HasActiveLabels).ToList();
    }

    public async Task<List<TagSummaryItem>> LoadAllPersistedTagSummariesAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string NormalizedTag, string TagName, int UsageCount)>(
            """
            SELECT NormalizedTag, MIN(TagName) AS TagName, COUNT(DISTINCT ItemId) AS UsageCount
            FROM footage_tags
            GROUP BY NormalizedTag
            ORDER BY UsageCount DESC, TagName ASC
            """);

        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.TagName))
            .Select(r => new TagSummaryItem
            {
                Name = r.TagName,
                NormalizedName = r.NormalizedTag,
                Count = r.UsageCount
            })
            .ToList();
    }

    public async Task<string?> SaveFootageLabelStateAsync(
        IReadOnlyList<string> lookupKeys,
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime? updatedUtc = null,
        bool markPendingCloudSync = true,
        bool? keepTombstoneIfCleared = null)
    {
        var cleanKeys = lookupKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cleanKeys.Count == 0)
        {
            return null;
        }

        var normalizedTags = new List<(string Display, string Norm)>();
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawTag in tags)
        {
            string display = FootageLabelEngine.NormalizeTagDisplay(rawTag);
            if (string.IsNullOrEmpty(display)) continue;
            string norm = display.ToLowerInvariant();
            if (seenTags.Add(norm))
            {
                normalizedTags.Add((display, norm));
            }
        }

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        // Resolve existing ItemId(s) matching strong keys first, then fallback keys
        var matchedIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in cleanKeys.Where(k => !FootageLabelEngine.IsFallbackSignatureKey(k)))
        {
            var found = await conn.QueryFirstOrDefaultAsync<string?>(
                "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                new { Key = key },
                tx);
            if (!string.IsNullOrWhiteSpace(found) && seenIds.Add(found))
            {
                matchedIds.Add(found);
            }
        }

        if (matchedIds.Count == 0)
        {
            foreach (var key in cleanKeys.Where(FootageLabelEngine.IsFallbackSignatureKey))
            {
                var found = await conn.QueryFirstOrDefaultAsync<string?>(
                    "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                    new { Key = key },
                    tx);
                if (!string.IsNullOrWhiteSpace(found) && seenIds.Add(found))
                {
                    matchedIds.Add(found);
                }
            }
        }

        bool hasCloudIdentity = cleanKeys.Any(k => k.StartsWith("DRIVE::", StringComparison.OrdinalIgnoreCase));
        if (!hasCloudIdentity && matchedIds.Count > 0)
        {
            long driveKeyCount = await conn.QuerySingleAsync<long>(
                "SELECT COUNT(1) FROM footage_label_keys WHERE ItemId IN @Ids AND LookupKey LIKE 'DRIVE::%'",
                new { Ids = matchedIds },
                tx);
            hasCloudIdentity = driveKeyCount > 0;
        }

        bool shouldKeepTombstone = keepTombstoneIfCleared ?? hasCloudIdentity;

        if (!isFavorite && normalizedTags.Count == 0 && !shouldKeepTombstone)
        {
            foreach (var id in matchedIds)
            {
                await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @ItemId", new { ItemId = id }, tx);
                await conn.ExecuteAsync("DELETE FROM footage_label_keys WHERE ItemId = @ItemId", new { ItemId = id }, tx);
                await conn.ExecuteAsync("DELETE FROM footage_labels WHERE ItemId = @ItemId", new { ItemId = id }, tx);
            }
            await tx.CommitAsync();
            return null;
        }

        string primaryId = matchedIds.Count > 0 ? matchedIds[0] : Guid.NewGuid().ToString("N");
        DateTime effectiveUtc = updatedUtc.HasValue
            ? (updatedUtc.Value.Kind == DateTimeKind.Utc ? updatedUtc.Value : updatedUtc.Value.ToUniversalTime())
            : DateTime.UtcNow;
        string nowUtcStr = effectiveUtc.ToString("O");

        int existingCloudChunks = 0;
        if (matchedIds.Count > 0)
        {
            existingCloudChunks = (int)await conn.QuerySingleAsync<long>(
                "SELECT COALESCE(MAX(CloudTagChunks), 0) FROM footage_labels WHERE ItemId IN @Ids",
                new { Ids = matchedIds },
                tx);
        }

        // Merge away any duplicate ItemIds that previously split before hash/cloud reconciliation
        for (int i = 1; i < matchedIds.Count; i++)
        {
            string dupId = matchedIds[i];
            await conn.ExecuteAsync(
                "UPDATE OR IGNORE footage_label_keys SET ItemId = @PrimaryId WHERE ItemId = @DupId",
                new { PrimaryId = primaryId, DupId = dupId },
                tx);
            await conn.ExecuteAsync("DELETE FROM footage_label_keys WHERE ItemId = @DupId", new { DupId = dupId }, tx);
            await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @DupId", new { DupId = dupId }, tx);
            await conn.ExecuteAsync("DELETE FROM footage_labels WHERE ItemId = @DupId", new { DupId = dupId }, tx);
        }

        await conn.ExecuteAsync(
            """
            INSERT INTO footage_labels (ItemId, IsFavorite, FavoritedUtc, UpdatedUtc, PendingCloudSync, CloudTagChunks)
            VALUES (@ItemId, @IsFavorite, @FavoritedUtc, @UpdatedUtc, @PendingCloudSync, @CloudTagChunks)
            ON CONFLICT(ItemId) DO UPDATE SET
                IsFavorite = excluded.IsFavorite,
                FavoritedUtc = CASE
                    WHEN excluded.IsFavorite = 1 AND footage_labels.FavoritedUtc IS NULL THEN excluded.UpdatedUtc
                    WHEN excluded.IsFavorite = 0 THEN NULL
                    ELSE footage_labels.FavoritedUtc
                END,
                UpdatedUtc = excluded.UpdatedUtc,
                PendingCloudSync = excluded.PendingCloudSync,
                CloudTagChunks = MAX(footage_labels.CloudTagChunks, excluded.CloudTagChunks)
            """,
            new
            {
                ItemId = primaryId,
                IsFavorite = isFavorite ? 1 : 0,
                FavoritedUtc = isFavorite ? nowUtcStr : null,
                UpdatedUtc = nowUtcStr,
                PendingCloudSync = markPendingCloudSync ? 1 : 0,
                CloudTagChunks = existingCloudChunks
            },
            tx);

        foreach (var key in cleanKeys)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_label_keys (LookupKey, ItemId)
                VALUES (@LookupKey, @ItemId)
                ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                """,
                new { LookupKey = key, ItemId = primaryId },
                tx);
        }

        await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @ItemId", new { ItemId = primaryId }, tx);

        foreach (var (display, norm) in normalizedTags)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_tags (ItemId, TagName, NormalizedTag, CreatedUtc)
                VALUES (@ItemId, @TagName, @NormalizedTag, @CreatedUtc)
                ON CONFLICT(ItemId, NormalizedTag) DO UPDATE SET TagName = excluded.TagName
                """,
                new
                {
                    ItemId = primaryId,
                    TagName = display,
                    NormalizedTag = norm,
                    CreatedUtc = nowUtcStr
                },
                tx);
        }

        await tx.CommitAsync();
        return primaryId;
    }

    public async Task MarkFootageLabelCloudSyncedAsync(
        string itemId,
        DateTime syncedUpdatedUtc,
        int writtenCloudTagChunks)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        await using var conn = OpenConnection();
        var currentUpdatedRaw = await conn.QueryFirstOrDefaultAsync<string?>(
            "SELECT UpdatedUtc FROM footage_labels WHERE ItemId = @ItemId",
            new { ItemId = itemId });
        if (currentUpdatedRaw is null) return;

        DateTime currentUtc = TryParseIsoUtc(currentUpdatedRaw, out var parsed) ? parsed : DateTime.UnixEpoch;
        DateTime targetUtc = syncedUpdatedUtc.Kind == DateTimeKind.Utc
            ? syncedUpdatedUtc
            : syncedUpdatedUtc.ToUniversalTime();

        // Only clear PendingCloudSync if no newer local edit happened while the PATCH request was in flight
        bool stillCurrent = currentUtc <= targetUtc.AddMilliseconds(5);
        await conn.ExecuteAsync(
            """
            UPDATE footage_labels
            SET PendingCloudSync = CASE WHEN @ClearPending = 1 THEN 0 ELSE PendingCloudSync END,
                CloudTagChunks = @CloudTagChunks
            WHERE ItemId = @ItemId
            """,
            new
            {
                ItemId = itemId,
                ClearPending = stillCurrent ? 1 : 0,
                CloudTagChunks = Math.Max(0, writtenCloudTagChunks)
            });
    }

    public async Task LinkFootageLabelKeysBatchAsync(IEnumerable<(string LookupKey, string ItemId)> links)
    {
        var list = links
            .Where(l => !string.IsNullOrWhiteSpace(l.LookupKey) && !string.IsNullOrWhiteSpace(l.ItemId))
            .GroupBy(l => l.LookupKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        if (list.Count == 0) return;

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        foreach (var (lookupKey, itemId) in list)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_label_keys (LookupKey, ItemId)
                VALUES (@LookupKey, @ItemId)
                ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                """,
                new { LookupKey = lookupKey, ItemId = itemId },
                tx);
        }

        await tx.CommitAsync();
    }
}
