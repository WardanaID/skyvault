using System.Globalization;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Pure, testable logic for footage identity keys, tag normalization, autocomplete suggestions,
/// Google Drive public <c>properties</c> serialization, label hydration across scans/syncs,
/// and Favorites &amp; Tags filtering.
/// </summary>
public static class FootageLabelEngine
{
    public const int MaxTagLength = 40;

    // Google Drive API v3 public `properties` keys (visible across any OAuth client / Rclone on the same Google account)
    public const string DrivePropMarkerKey = "sv_lbl";
    public const string DrivePropFavoriteKey = "sv_fav";
    public const string DrivePropUpdatedTsKey = "sv_lbl_ts";
    public const string DrivePropTagChunkPrefix = "sv_t";
    public const int MaxDriveTagChunks = 16;
    public const int MaxDrivePropertyEntryUtf8Bytes = 124; // Google Drive API hard limit on key + value UTF-8 bytes
    public const int MaxTagChunkValueUtf8Bytes = 112; // 6 ("sv_t15") + 112 = 118 <= 124 bytes

    public const string DriveLabeledFilesQuery =
        "properties has { key='sv_lbl' and value='1' and visibility='PUBLIC' } and trashed = false";

    /// <summary>
    /// Builds deterministic strong identity keys (Drive ID, MD5, Local path) and an optional
    /// filename+size fallback key so favorites and tags survive SD-to-Cloud sync and drive letter changes.
    /// </summary>
    public static List<string> BuildIdentityKeys(UnifiedFootageItem item, bool includeFallbackSignature = true)
    {
        var keys = new List<string>(5);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddKey(string key)
        {
            if (!string.IsNullOrWhiteSpace(key) && seen.Add(key))
            {
                keys.Add(key);
            }
        }

        if (!string.IsNullOrWhiteSpace(item.CloudFileId))
        {
            AddKey($"DRIVE::{item.CloudFileId.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(item.Md5Checksum))
        {
            AddKey($"MD5::{item.Md5Checksum.Trim().ToLowerInvariant()}");
        }

        if (!string.IsNullOrWhiteSpace(item.CloudMd5Checksum))
        {
            AddKey($"MD5::{item.CloudMd5Checksum.Trim().ToLowerInvariant()}");
        }

        if (!string.IsNullOrWhiteSpace(item.LocalFilePath))
        {
            AddKey($"LOCAL::{item.LocalFilePath.Trim()}");
        }

        if (includeFallbackSignature && !string.IsNullOrWhiteSpace(item.FileName) && item.SizeBytes >= 1024)
        {
            AddKey($"SIG::{item.FileName.Trim().ToLowerInvariant()}::{item.SizeBytes}");
        }

        if (keys.Count == 0 && !string.IsNullOrWhiteSpace(item.UniqueKey))
        {
            AddKey($"KEY::{item.UniqueKey.Trim()}");
        }

        return keys;
    }

    public static bool IsFallbackSignatureKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.StartsWith("SIG::", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a raw user-entered tag name by trimming, collapsing internal whitespace,
    /// stripping control characters, and clamping to <see cref="MaxTagLength"/>.
    /// </summary>
    public static string NormalizeTagDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var chars = new List<char>(raw.Length);
        bool prevWasSpace = true;

        foreach (char c in raw)
        {
            if (char.IsControl(c)) continue;
            if (char.IsWhiteSpace(c))
            {
                if (!prevWasSpace)
                {
                    chars.Add(' ');
                    prevWasSpace = true;
                }
            }
            else
            {
                chars.Add(c);
                prevWasSpace = false;
            }
        }

        while (chars.Count > 0 && chars[^1] == ' ')
        {
            chars.RemoveAt(chars.Count - 1);
        }

        if (chars.Count == 0) return string.Empty;

        string cleaned = new string(chars.ToArray());
        if (cleaned.Length > MaxTagLength)
        {
            cleaned = cleaned[..MaxTagLength].TrimEnd();
        }
        return cleaned;
    }

    public static string NormalizeTagKey(string? raw) => NormalizeTagDisplay(raw).ToLowerInvariant();

    /// <summary>
    /// Splits optional comma-separated custom tag input into normalized, deduplicated canonical tag names,
    /// reusing the canonical casing of any matching existing tag.
    /// </summary>
    public static List<string> ParseAndResolveTags(string? rawInput, IEnumerable<string> existingTagNames)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return [];

        var canonicalByNorm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingTagNames)
        {
            string display = NormalizeTagDisplay(existing);
            string norm = display.ToLowerInvariant();
            if (!string.IsNullOrEmpty(norm) && !canonicalByNorm.ContainsKey(norm))
            {
                canonicalByNorm[norm] = display;
            }
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var parts = rawInput.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            string display = NormalizeTagDisplay(part);
            if (string.IsNullOrEmpty(display)) continue;

            string norm = display.ToLowerInvariant();
            if (!seen.Add(norm)) continue;

            result.Add(canonicalByNorm.TryGetValue(norm, out var existingDisplay) ? existingDisplay : display);
        }

        return result;
    }

    /// <summary>
    /// Builds ranked autocomplete dropdown suggestions matching the current query while excluding
    /// tags already assigned to the active footage item.
    /// </summary>
    public static List<TagSummaryItem> BuildTagSuggestions(
        string? query,
        IEnumerable<TagSummaryItem> knownTags,
        IEnumerable<string> alreadyAssignedTags,
        int maxResults = 16)
    {
        var assignedSet = new HashSet<string>(
            alreadyAssignedTags.Select(NormalizeTagKey).Where(k => !string.IsNullOrEmpty(k)),
            StringComparer.OrdinalIgnoreCase);

        string normQuery = NormalizeTagDisplay(query);

        var deduped = new Dictionary<string, TagSummaryItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in knownTags)
        {
            string display = NormalizeTagDisplay(tag.Name);
            if (string.IsNullOrEmpty(display)) continue;
            string norm = display.ToLowerInvariant();
            if (assignedSet.Contains(norm)) continue;

            if (!deduped.TryGetValue(norm, out var existing))
            {
                deduped[norm] = new TagSummaryItem
                {
                    Name = display,
                    NormalizedName = norm,
                    Count = Math.Max(0, tag.Count)
                };
            }
            else if (tag.Count > existing.Count)
            {
                existing.Count = tag.Count;
            }
        }

        IEnumerable<TagSummaryItem> candidates = deduped.Values;

        if (!string.IsNullOrEmpty(normQuery))
        {
            candidates = candidates
                .Where(t => t.Name.Contains(normQuery, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => string.Equals(t.Name, normQuery, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(t => t.Name.StartsWith(normQuery, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(t => t.Count)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            candidates = candidates
                .OrderByDescending(t => t.Count)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase);
        }

        return candidates.Take(Math.Max(1, maxResults)).ToList();
    }

    /// <summary>
    /// Hydrates <see cref="UnifiedFootageItem.IsFavorite"/> and <see cref="UnifiedFootageItem.Tags"/> from
    /// persisted snapshots and collects newly discovered alias keys (e.g. Drive ID or MD5 discovered after upload)
    /// that should be linked back in SQLite.
    /// </summary>
    public static List<(string LookupKey, string ItemId)> HydrateCatalogLabels(
        IList<UnifiedFootageItem> catalog,
        IReadOnlyList<FootageLabelSnapshot> persistedSnapshots,
        bool resetUnmatchedItems = false)
    {
        var linksToPersist = new List<(string LookupKey, string ItemId)>();
        if (catalog.Count == 0)
        {
            return linksToPersist;
        }

        if (persistedSnapshots.Count == 0)
        {
            if (resetUnmatchedItems)
            {
                foreach (var item in catalog)
                {
                    if (item.IsFavorite) item.IsFavorite = false;
                    if (item.Tags.Count > 0) item.ReplaceTags([]);
                }
            }
            return linksToPersist;
        }

        var snapshotByKey = new Dictionary<string, FootageLabelSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var snap in persistedSnapshots)
        {
            foreach (var key in snap.LookupKeys)
            {
                if (!string.IsNullOrWhiteSpace(key) && !snapshotByKey.ContainsKey(key))
                {
                    snapshotByKey[key] = snap;
                }
            }
        }

        foreach (var item in catalog)
        {
            var strongKeys = BuildIdentityKeys(item, includeFallbackSignature: false);
            var allKeys = BuildIdentityKeys(item, includeFallbackSignature: true);

            FootageLabelSnapshot? matched = null;
            foreach (var key in strongKeys)
            {
                if (snapshotByKey.TryGetValue(key, out var snap))
                {
                    matched = snap;
                    break;
                }
            }

            if (matched is null)
            {
                foreach (var key in allKeys)
                {
                    if (IsFallbackSignatureKey(key) && snapshotByKey.TryGetValue(key, out var snap))
                    {
                        matched = snap;
                        break;
                    }
                }
            }

            if (matched is null)
            {
                if (resetUnmatchedItems)
                {
                    if (item.IsFavorite) item.IsFavorite = false;
                    if (item.Tags.Count > 0) item.ReplaceTags([]);
                }
                continue;
            }

            if (item.IsFavorite != matched.IsFavorite)
            {
                item.IsFavorite = matched.IsFavorite;
            }

            if (!AreTagListsEqual(item.Tags, matched.Tags))
            {
                item.ReplaceTags(matched.Tags);
            }

            foreach (var key in allKeys)
            {
                if (!matched.LookupKeys.Contains(key))
                {
                    matched.LookupKeys.Add(key);
                    snapshotByKey[key] = matched;
                    linksToPersist.Add((key, matched.ItemId));
                }
            }
        }

        return linksToPersist;
    }

    private static bool AreTagListsEqual(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    // =========================================================================
    // Google Drive API v3 Public `properties` Serialization & Deserialization
    // =========================================================================

    public static (Dictionary<string, string?> Properties, int WrittenChunkCount) EncodeDrivePropertiesPatch(
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime updatedUtc,
        int previousCloudTagChunks = 0)
    {
        var chunks = PackTagsIntoDriveChunks(tags);
        var props = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DrivePropMarkerKey] = "1",
            [DrivePropFavoriteKey] = isFavorite ? "1" : "0",
            [DrivePropUpdatedTsKey] = ToUnixTimeMillisecondsString(updatedUtc)
        };

        for (int i = 0; i < chunks.Count; i++)
        {
            props[$"{DrivePropTagChunkPrefix}{i}"] = chunks[i];
        }

        int clearUpTo = Math.Min(MaxDriveTagChunks, Math.Max(previousCloudTagChunks, chunks.Count));
        for (int i = chunks.Count; i < clearUpTo; i++)
        {
            props[$"{DrivePropTagChunkPrefix}{i}"] = null;
        }

        return (props, chunks.Count);
    }

    public static Dictionary<string, string>? EncodeInitialDrivePropertiesForCreate(
        bool isFavorite,
        IReadOnlyList<string>? tags,
        DateTime? updatedUtc = null)
    {
        var cleanTags = tags ?? [];
        if (!isFavorite && cleanTags.Count == 0)
        {
            return null;
        }

        var chunks = PackTagsIntoDriveChunks(cleanTags);
        var props = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DrivePropMarkerKey] = "1",
            [DrivePropFavoriteKey] = isFavorite ? "1" : "0",
            [DrivePropUpdatedTsKey] = ToUnixTimeMillisecondsString(updatedUtc ?? DateTime.UtcNow)
        };

        for (int i = 0; i < chunks.Count; i++)
        {
            props[$"{DrivePropTagChunkPrefix}{i}"] = chunks[i];
        }

        return props;
    }

    public static CloudFileLabelMetadata ParseCloudFileLabelMetadata(
        JsonElement fileJson,
        string driveFileId,
        string accountId,
        string name,
        long sizeBytes,
        string md5Checksum)
    {
        if (fileJson.ValueKind != JsonValueKind.Object ||
            !fileJson.TryGetProperty("properties", out var propsEl) ||
            propsEl.ValueKind != JsonValueKind.Object)
        {
            return new CloudFileLabelMetadata
            {
                DriveFileId = driveFileId,
                AccountId = accountId,
                Name = name,
                SizeBytes = sizeBytes,
                Md5Checksum = md5Checksum,
                HasSkyVaultLabelState = false
            };
        }

        bool hasMarker = propsEl.TryGetProperty(DrivePropMarkerKey, out var markerEl) &&
                         markerEl.ValueKind == JsonValueKind.String &&
                         !string.IsNullOrWhiteSpace(markerEl.GetString());
        bool hasFavProp = propsEl.TryGetProperty(DrivePropFavoriteKey, out var favEl) &&
                          favEl.ValueKind == JsonValueKind.String;
        bool hasTsProp = propsEl.TryGetProperty(DrivePropUpdatedTsKey, out var tsEl) &&
                         tsEl.ValueKind == JsonValueKind.String;

        var chunkEntries = new SortedDictionary<int, string>();
        foreach (var prop in propsEl.EnumerateObject())
        {
            if (prop.Name.StartsWith(DrivePropTagChunkPrefix, StringComparison.Ordinal) &&
                int.TryParse(prop.Name[DrivePropTagChunkPrefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int chunkIdx) &&
                chunkIdx >= 0 && chunkIdx < MaxDriveTagChunks &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                string val = prop.Value.GetString() ?? string.Empty;
                if (!string.IsNullOrEmpty(val))
                {
                    chunkEntries[chunkIdx] = val;
                }
            }
        }

        bool hasState = hasMarker || hasFavProp || hasTsProp || chunkEntries.Count > 0;
        if (!hasState)
        {
            return new CloudFileLabelMetadata
            {
                DriveFileId = driveFileId,
                AccountId = accountId,
                Name = name,
                SizeBytes = sizeBytes,
                Md5Checksum = md5Checksum,
                HasSkyVaultLabelState = false
            };
        }

        bool isFav = hasFavProp && string.Equals(favEl.GetString()?.Trim(), "1", StringComparison.Ordinal);

        DateTime updatedUtc = DateTime.UnixEpoch;
        if (hasTsProp &&
            long.TryParse(tsEl.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long epochMs) &&
            epochMs > 0)
        {
            try
            {
                updatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime;
            }
            catch
            {
                updatedUtc = DateTime.UnixEpoch;
            }
        }

        var tags = UnpackTagsFromDriveChunks(chunkEntries.Values);
        int rawChunkCount = chunkEntries.Count > 0 ? chunkEntries.Keys.Max() + 1 : 0;

        return new CloudFileLabelMetadata
        {
            DriveFileId = driveFileId,
            AccountId = accountId,
            Name = name,
            SizeBytes = sizeBytes,
            Md5Checksum = md5Checksum,
            HasSkyVaultLabelState = true,
            IsFavorite = isFav,
            Tags = tags,
            UpdatedUtc = updatedUtc,
            RawTagChunkCount = rawChunkCount
        };
    }

    public static List<string> PackTagsIntoDriveChunks(IReadOnlyList<string> tags)
    {
        var chunks = new List<string>();
        if (tags.Count == 0) return chunks;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new StringBuilder();
        int currentUtf8Bytes = 0;

        foreach (var raw in tags)
        {
            string normalized = NormalizeTagDisplay(raw);
            if (string.IsNullOrEmpty(normalized)) continue;
            if (!seen.Add(normalized.ToLowerInvariant())) continue;

            string escaped = EscapeDriveTagToken(normalized);
            int tokenBytes = Encoding.UTF8.GetByteCount(escaped);
            if (tokenBytes > MaxTagChunkValueUtf8Bytes)
            {
                escaped = TruncateToMaxUtf8Bytes(escaped, MaxTagChunkValueUtf8Bytes);
                tokenBytes = Encoding.UTF8.GetByteCount(escaped);
                if (tokenBytes == 0) continue;
            }

            int addedBytes = current.Length == 0 ? tokenBytes : (1 + tokenBytes);
            if (current.Length > 0 && (currentUtf8Bytes + addedBytes) > MaxTagChunkValueUtf8Bytes)
            {
                chunks.Add(current.ToString());
                if (chunks.Count >= MaxDriveTagChunks)
                {
                    return chunks;
                }
                current.Clear();
                currentUtf8Bytes = 0;
                addedBytes = tokenBytes;
            }

            if (current.Length > 0)
            {
                current.Append('|');
            }
            current.Append(escaped);
            currentUtf8Bytes += addedBytes;
        }

        if (current.Length > 0 && chunks.Count < MaxDriveTagChunks)
        {
            chunks.Add(current.ToString());
        }

        return chunks;
    }

    public static List<string> UnpackTagsFromDriveChunks(IEnumerable<string> chunks)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var chunk in chunks)
        {
            if (string.IsNullOrEmpty(chunk)) continue;

            var sb = new StringBuilder(chunk.Length);
            bool escaping = false;

            void FlushToken()
            {
                string display = NormalizeTagDisplay(sb.ToString());
                sb.Clear();
                if (!string.IsNullOrEmpty(display) && seen.Add(display.ToLowerInvariant()))
                {
                    result.Add(display);
                }
            }

            foreach (char c in chunk)
            {
                if (escaping)
                {
                    sb.Append(c);
                    escaping = false;
                }
                else if (c == '\\')
                {
                    escaping = true;
                }
                else if (c == '|')
                {
                    FlushToken();
                }
                else
                {
                    sb.Append(c);
                }
            }

            if (escaping)
            {
                sb.Append('\\');
            }
            FlushToken();
        }

        return result;
    }

    private static string EscapeDriveTagToken(string raw) =>
        raw.Replace("\\", "\\\\", StringComparison.Ordinal)
           .Replace("|", "\\|", StringComparison.Ordinal);

    private static string TruncateToMaxUtf8Bytes(string text, int maxUtf8Bytes)
    {
        var sb = new StringBuilder(text.Length);
        int byteCount = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (byteCount + runeBytes > maxUtf8Bytes)
            {
                break;
            }
            sb.Append(rune);
            byteCount += runeBytes;
        }

        // Avoid trailing dangling escape backslash after truncation
        while (sb.Length > 0 && sb[^1] == '\\')
        {
            int slashCount = 0;
            for (int i = sb.Length - 1; i >= 0 && sb[i] == '\\'; i--) slashCount++;
            if (slashCount % 2 == 1)
            {
                sb.Length--;
            }
            else
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static string ToUnixTimeMillisecondsString(DateTime utc)
    {
        DateTime normalized = utc.Kind switch
        {
            DateTimeKind.Utc => utc,
            DateTimeKind.Local => utc.ToUniversalTime(),
            _ => DateTime.SpecifyKind(utc, DateTimeKind.Utc)
        };
        long ms = Math.Max(1L, new DateTimeOffset(normalized).ToUnixTimeMilliseconds());
        return ms.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Computes catalog-wide tag summaries (sorted by usage count descending, then alphabetically).
    /// </summary>
    public static List<TagSummaryItem> BuildCatalogTagSummaries(IEnumerable<UnifiedFootageItem> catalog)
    {
        var counts = new Dictionary<string, TagSummaryItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in catalog)
        {
            var seenOnItem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawTag in item.Tags)
            {
                string display = NormalizeTagDisplay(rawTag);
                if (string.IsNullOrEmpty(display)) continue;
                string norm = display.ToLowerInvariant();
                if (!seenOnItem.Add(norm)) continue;

                if (!counts.TryGetValue(norm, out var entry))
                {
                    entry = new TagSummaryItem
                    {
                        Name = display,
                        NormalizedName = norm,
                        Count = 0
                    };
                    counts[norm] = entry;
                }
                entry.Count++;
            }
        }

        return counts.Values
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Filters catalog footage for the Favorites &amp; Tags view (all labeled = Favorit OR has >= 1 tag,
    /// Favorites only, or Tagged only, optionally narrowed by a specific tag).
    /// </summary>
    public static IEnumerable<UnifiedFootageItem> FilterLabeledCatalog(
        IEnumerable<UnifiedFootageItem> catalog,
        FavoritesFilterMode mode = FavoritesFilterMode.AllLabeled,
        string? selectedTag = null)
    {
        var query = mode switch
        {
            FavoritesFilterMode.FavoritesOnly => catalog.Where(i => i.IsFavorite),
            FavoritesFilterMode.TaggedOnly => catalog.Where(i => i.HasTags),
            _ => catalog.Where(i => i.HasFavoriteOrTags)
        };

        string normTag = NormalizeTagDisplay(selectedTag);
        if (!string.IsNullOrEmpty(normTag))
        {
            query = query.Where(i => i.HasTag(normTag));
        }

        return query;
    }
}
