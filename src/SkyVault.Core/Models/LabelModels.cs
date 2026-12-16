namespace SkyVault.Core.Models;

public sealed class TagSummaryItem
{
    public string Name { get; init; } = string.Empty;
    public string NormalizedName { get; init; } = string.Empty;
    public int Count { get; set; }

    public bool HasCount => Count > 0;
    public string CountText => Count > 0 ? Count.ToString() : string.Empty;
    public string DisplayWithCount => Count > 0 ? $"{Name} ({Count})" : Name;

    public override string ToString() => Name;
}

public sealed class FootageLabelSnapshot
{
    public string ItemId { get; set; } = string.Empty;
    public bool IsFavorite { get; set; }
    public List<string> Tags { get; set; } = [];
    public HashSet<string> LookupKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public bool PendingCloudSync { get; set; }
    public int CloudTagChunks { get; set; }
    public bool HasActiveLabels => IsFavorite || Tags.Count > 0;
}

public sealed class CloudFileLabelMetadata
{
    public string DriveFileId { get; init; } = string.Empty;
    public string AccountId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Md5Checksum { get; init; } = string.Empty;
    public bool HasSkyVaultLabelState { get; init; }
    public bool IsFavorite { get; init; }
    public List<string> Tags { get; init; } = [];
    public DateTime UpdatedUtc { get; init; } = DateTime.UnixEpoch;
    public int RawTagChunkCount { get; init; }
}

public sealed class PendingCloudLabelPush
{
    public string ItemId { get; init; } = string.Empty;
    public string DriveFileId { get; init; } = string.Empty;
    public string AccountId { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public bool IsFavorite { get; init; }
    public List<string> Tags { get; init; } = [];
    public DateTime UpdatedUtc { get; init; } = DateTime.UtcNow;
    public int PreviousCloudTagChunks { get; init; }
}
