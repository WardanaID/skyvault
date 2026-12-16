namespace SkyVault.Core.Models;

public enum FootageMediaType
{
    Video,
    Photo,
    RawPhoto
}

public enum FootageSyncStatus
{
    LocalOnly,
    Staging,
    Queued,
    Uploading,
    Paused,
    SyncedBoth,
    CloudOnly,
    Error
}

public enum TimelineFilterMode
{
    All,
    PendingUpload,
    SyncedCloud,
    OnSdCard
}

public enum MediaFilterMode
{
    AllMedia,
    VideosOnly,
    PhotosAndRawOnly
}

public enum FlightMapSourceFilter
{
    All,
    Cloud,
    MemoryCard
}

public enum FavoritesFilterMode
{
    AllLabeled,
    FavoritesOnly,
    TaggedOnly
}

public enum CloudStreamQuality
{
    Auto = 0,
    DataSaver = 1,
    StandardBuffered = 2,
    Original = 3
}

public enum TimelineRailMarkerKind
{
    PrimaryLabel,
    Dot
}
