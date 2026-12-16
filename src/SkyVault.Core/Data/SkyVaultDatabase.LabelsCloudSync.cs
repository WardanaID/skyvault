using Dapper;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
    public async Task<bool> ReconcileCloudLabelsBatchAsync(IEnumerable<CloudFileLabelMetadata> cloudFiles)
    {
        var list = cloudFiles
            .Where(c => !string.IsNullOrWhiteSpace(c.DriveFileId))
            .ToList();
        if (list.Count == 0) return false;

        bool anyLocalChange = false;

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        foreach (var cloud in list)
        {
            var keys = new List<string>(3) { $"DRIVE::{cloud.DriveFileId.Trim()}" };
            if (!string.IsNullOrWhiteSpace(cloud.Md5Checksum))
            {
                keys.Add($"MD5::{cloud.Md5Checksum.Trim().ToLowerInvariant()}");
            }
            if (!string.IsNullOrWhiteSpace(cloud.Name) && cloud.SizeBytes >= 1024)
            {
                keys.Add($"SIG::{cloud.Name.Trim().ToLowerInvariant()}::{cloud.SizeBytes}");
            }

            string? matchedId = null;
            foreach (var key in keys.Where(k => !FootageLabelEngine.IsFallbackSignatureKey(k)))
            {
                matchedId = await conn.QueryFirstOrDefaultAsync<string?>(
                    "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                    new { Key = key },
                    tx);
                if (!string.IsNullOrWhiteSpace(matchedId)) break;
            }
            if (string.IsNullOrWhiteSpace(matchedId))
            {
                foreach (var key in keys.Where(FootageLabelEngine.IsFallbackSignatureKey))
                {
                    matchedId = await conn.QueryFirstOrDefaultAsync<string?>(
                        "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                        new { Key = key },
                        tx);
                    if (!string.IsNullOrWhiteSpace(matchedId)) break;
                }
            }

            if (!cloud.HasSkyVaultLabelState)
            {
                if (!string.IsNullOrWhiteSpace(matchedId))
                {
                    // Local label exists for this Drive file that hasn't been pushed to Drive properties yet
                    var localRow = await conn.QueryFirstOrDefaultAsync<(long IsFavorite, long TagCount)>(
                        """
                        SELECT fl.IsFavorite,
                               (SELECT COUNT(1) FROM footage_tags ft WHERE ft.ItemId = fl.ItemId) AS TagCount
                        FROM footage_labels fl
                        WHERE fl.ItemId = @ItemId
                        """,
                        new { ItemId = matchedId },
                        tx);

                    foreach (var key in keys)
                    {
                        await conn.ExecuteAsync(
                            """
                            INSERT INTO footage_label_keys (LookupKey, ItemId)
                            VALUES (@LookupKey, @ItemId)
                            ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                            """,
                            new { LookupKey = key, ItemId = matchedId },
                            tx);
                    }

                    if (localRow.IsFavorite != 0 || localRow.TagCount > 0)
                    {
                        await conn.ExecuteAsync(
                            "UPDATE footage_labels SET PendingCloudSync = 1 WHERE ItemId = @ItemId",
                            new { ItemId = matchedId },
                            tx);
                    }
                }
                continue;
            }

            DateTime cloudUtc = cloud.UpdatedUtc.Kind == DateTimeKind.Utc
                ? cloud.UpdatedUtc
                : cloud.UpdatedUtc.ToUniversalTime();
            string cloudUtcStr = cloudUtc.ToString("O");

            if (string.IsNullOrWhiteSpace(matchedId))
            {
                if (!cloud.IsFavorite && cloud.Tags.Count == 0)
                {
                    // Cleared cloud tombstone with no local record — nothing to materialize locally
                    continue;
                }

                string newId = Guid.NewGuid().ToString("N");
                await conn.ExecuteAsync(
                    """
                    INSERT INTO footage_labels (ItemId, IsFavorite, FavoritedUtc, UpdatedUtc, PendingCloudSync, CloudTagChunks)
                    VALUES (@ItemId, @IsFavorite, @FavoritedUtc, @UpdatedUtc, 0, @CloudTagChunks)
                    """,
                    new
                    {
                        ItemId = newId,
                        IsFavorite = cloud.IsFavorite ? 1 : 0,
                        FavoritedUtc = cloud.IsFavorite ? cloudUtcStr : null,
                        UpdatedUtc = cloudUtcStr,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);

                foreach (var key in keys)
                {
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO footage_label_keys (LookupKey, ItemId)
                        VALUES (@LookupKey, @ItemId)
                        ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                        """,
                        new { LookupKey = key, ItemId = newId },
                        tx);
                }

                foreach (var tag in cloud.Tags)
                {
                    string display = FootageLabelEngine.NormalizeTagDisplay(tag);
                    if (string.IsNullOrEmpty(display)) continue;
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO footage_tags (ItemId, TagName, NormalizedTag, CreatedUtc)
                        VALUES (@ItemId, @TagName, @NormalizedTag, @CreatedUtc)
                        ON CONFLICT(ItemId, NormalizedTag) DO UPDATE SET TagName = excluded.TagName
                        """,
                        new
                        {
                            ItemId = newId,
                            TagName = display,
                            NormalizedTag = display.ToLowerInvariant(),
                            CreatedUtc = cloudUtcStr
                        },
                        tx);
                }

                anyLocalChange = true;
                continue;
            }

            // Both local record and cloud state exist — resolve via timestamp (Last-Write-Wins)
            var existing = await conn.QueryFirstOrDefaultAsync<(long IsFavorite, string UpdatedUtc, long CloudTagChunks)>(
                "SELECT IsFavorite, UpdatedUtc, CloudTagChunks FROM footage_labels WHERE ItemId = @ItemId",
                new { ItemId = matchedId },
                tx);

            foreach (var key in keys)
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO footage_label_keys (LookupKey, ItemId)
                    VALUES (@LookupKey, @ItemId)
                    ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                    """,
                    new { LookupKey = key, ItemId = matchedId },
                    tx);
            }

            DateTime localUtc = TryParseIsoUtc(existing.UpdatedUtc, out var parsedLocal)
                ? parsedLocal
                : DateTime.UnixEpoch;
            long cloudMs = new DateTimeOffset(cloudUtc).ToUnixTimeMilliseconds();
            long localMs = new DateTimeOffset(localUtc).ToUnixTimeMilliseconds();

            if (cloudMs > localMs)
            {
                // Cloud is strictly newer (edited on another device) -> apply cloud state locally
                await conn.ExecuteAsync(
                    """
                    UPDATE footage_labels
                    SET IsFavorite = @IsFavorite,
                        FavoritedUtc = CASE
                            WHEN @IsFavorite = 1 AND FavoritedUtc IS NULL THEN @UpdatedUtc
                            WHEN @IsFavorite = 0 THEN NULL
                            ELSE FavoritedUtc
                        END,
                        UpdatedUtc = @UpdatedUtc,
                        PendingCloudSync = 0,
                        CloudTagChunks = @CloudTagChunks
                    WHERE ItemId = @ItemId
                    """,
                    new
                    {
                        ItemId = matchedId,
                        IsFavorite = cloud.IsFavorite ? 1 : 0,
                        UpdatedUtc = cloudUtcStr,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);

                await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @ItemId", new { ItemId = matchedId }, tx);
                foreach (var tag in cloud.Tags)
                {
                    string display = FootageLabelEngine.NormalizeTagDisplay(tag);
                    if (string.IsNullOrEmpty(display)) continue;
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO footage_tags (ItemId, TagName, NormalizedTag, CreatedUtc)
                        VALUES (@ItemId, @TagName, @NormalizedTag, @CreatedUtc)
                        ON CONFLICT(ItemId, NormalizedTag) DO UPDATE SET TagName = excluded.TagName
                        """,
                        new
                        {
                            ItemId = matchedId,
                            TagName = display,
                            NormalizedTag = display.ToLowerInvariant(),
                            CreatedUtc = cloudUtcStr
                        },
                        tx);
                }

                anyLocalChange = true;
            }
            else if (localMs > cloudMs)
            {
                // Local is strictly newer (edited offline here) -> keep local and queue push to Drive
                await conn.ExecuteAsync(
                    """
                    UPDATE footage_labels
                    SET PendingCloudSync = 1,
                        CloudTagChunks = MAX(CloudTagChunks, @CloudTagChunks)
                    WHERE ItemId = @ItemId
                    """,
                    new
                    {
                        ItemId = matchedId,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);
            }
            else
            {
                await conn.ExecuteAsync(
                    """
                    UPDATE footage_labels
                    SET PendingCloudSync = 0,
                        CloudTagChunks = @CloudTagChunks
                    WHERE ItemId = @ItemId
                    """,
                    new
                    {
                        ItemId = matchedId,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);
            }
        }

        await tx.CommitAsync();
        return anyLocalChange;
    }

    public async Task<List<PendingCloudLabelPush>> GetPendingCloudLabelPushesAsync(string? accountIdFilter = null)
    {
        await using var conn = OpenConnection();

        var pendingLabels = (await conn.QueryAsync<(string ItemId, long IsFavorite, string UpdatedUtc, long CloudTagChunks)>(
                "SELECT ItemId, IsFavorite, UpdatedUtc, CloudTagChunks FROM footage_labels WHERE PendingCloudSync = 1"))
            .ToList();

        if (pendingLabels.Count == 0)
        {
            return [];
        }

        var itemIds = pendingLabels.Select(p => p.ItemId).ToList();
        var keys = (await conn.QueryAsync<(string LookupKey, string ItemId)>(
                "SELECT LookupKey, ItemId FROM footage_label_keys WHERE ItemId IN @Ids",
                new { Ids = itemIds }))
            .GroupBy(k => k.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.LookupKey).ToList(), StringComparer.Ordinal);

        var tagsByItem = (await conn.QueryAsync<(string ItemId, string TagName)>(
                "SELECT ItemId, TagName FROM footage_tags WHERE ItemId IN @Ids ORDER BY CreatedUtc ASC, TagName ASC",
                new { Ids = itemIds }))
            .GroupBy(t => t.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TagName).ToList(), StringComparer.Ordinal);

        string cloudSql = string.IsNullOrWhiteSpace(accountIdFilter)
            ? "SELECT DriveFileId, AccountId, Name, Md5Checksum FROM cloud_files WHERE IsTrashed = 0"
            : "SELECT DriveFileId, AccountId, Name, Md5Checksum FROM cloud_files WHERE IsTrashed = 0 AND AccountId = @AccountId";

        var cloudRows = (await conn.QueryAsync<(string DriveFileId, string AccountId, string Name, string Md5Checksum)>(
                cloudSql,
                new { AccountId = accountIdFilter }))
            .ToList();

        var cloudByDriveId = new Dictionary<string, (string DriveFileId, string AccountId, string Name)>(StringComparer.Ordinal);
        var cloudByMd5 = new Dictionary<string, (string DriveFileId, string AccountId, string Name)>(StringComparer.OrdinalIgnoreCase);

        foreach (var cf in cloudRows)
        {
            if (string.IsNullOrWhiteSpace(cf.DriveFileId) || !CloudStreamService.IsRealGoogleDriveFileId(cf.DriveFileId))
            {
                continue;
            }
            cloudByDriveId[cf.DriveFileId] = (cf.DriveFileId, cf.AccountId, cf.Name);
            if (!string.IsNullOrWhiteSpace(cf.Md5Checksum) && !cloudByMd5.ContainsKey(cf.Md5Checksum))
            {
                cloudByMd5[cf.Md5Checksum] = (cf.DriveFileId, cf.AccountId, cf.Name);
            }
        }

        var pushes = new List<PendingCloudLabelPush>();
        foreach (var row in pendingLabels)
        {
            if (!keys.TryGetValue(row.ItemId, out var itemKeys)) continue;

            (string DriveFileId, string AccountId, string Name)? targetCloud = null;
            foreach (var k in itemKeys)
            {
                if (k.StartsWith("DRIVE::", StringComparison.OrdinalIgnoreCase))
                {
                    string id = k["DRIVE::".Length..];
                    if (cloudByDriveId.TryGetValue(id, out var matched))
                    {
                        targetCloud = matched;
                        break;
                    }
                }
            }

            if (targetCloud is null)
            {
                foreach (var k in itemKeys)
                {
                    if (k.StartsWith("MD5::", StringComparison.OrdinalIgnoreCase))
                    {
                        string md5 = k["MD5::".Length..];
                        if (cloudByMd5.TryGetValue(md5, out var matched))
                        {
                            targetCloud = matched;
                            break;
                        }
                    }
                }
            }

            if (targetCloud is null) continue;

            pushes.Add(new PendingCloudLabelPush
            {
                ItemId = row.ItemId,
                DriveFileId = targetCloud.Value.DriveFileId,
                AccountId = targetCloud.Value.AccountId,
                FileName = targetCloud.Value.Name,
                IsFavorite = row.IsFavorite != 0,
                Tags = tagsByItem.TryGetValue(row.ItemId, out var tList) ? tList : [],
                UpdatedUtc = TryParseIsoUtc(row.UpdatedUtc, out var dt) ? dt : DateTime.UtcNow,
                PreviousCloudTagChunks = (int)Math.Max(0, row.CloudTagChunks)
            });
        }

        return pushes;
    }
}
