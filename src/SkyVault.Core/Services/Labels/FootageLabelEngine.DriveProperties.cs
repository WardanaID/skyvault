using System.Globalization;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static partial class FootageLabelEngine
{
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
}
