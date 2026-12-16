using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Models;

public partial class DateTimelineGroup : ObservableObject
{
    public DateOnly Date { get; set; }
    public string DateHeader { get; set; } = string.Empty;
    public string SubHeader { get; set; } = string.Empty;
    public ObservableCollection<UnifiedFootageItem> Items { get; } = [];

    [ObservableProperty]
    private bool _isGroupSelected;

    [ObservableProperty]
    private double _cardWidth = 256;

    [ObservableProperty]
    private double _cardHeight = 192;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocation))]
    private string _locationSummary = string.Empty;

    public bool HasLocation => !string.IsNullOrWhiteSpace(LocationSummary);

    [ObservableProperty]
    private string _clipCountText = string.Empty;

    [ObservableProperty]
    private FootageSyncStatus _groupSyncStatus = FootageSyncStatus.LocalOnly;

    [ObservableProperty]
    private string _syncTooltipText = string.Empty;

    public int TotalCount => Items.Count;
    public int PendingCount => Items.Count(i => i.IsPendingUpload);
    public int SyncedCount => Items.Count(i => i.IsSyncedSafe);

    public void RefreshMetadata(string languageCode = "id-ID")
    {
        bool isId = languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);

        ClipCountText = isId
            ? $"{TotalCount} klip"
            : (TotalCount == 1 ? "1 clip" : $"{TotalCount} clips");
        SubHeader = ClipCountText;

        if (Items.Any(i => i.SyncStatus == FootageSyncStatus.Error))
        {
            GroupSyncStatus = FootageSyncStatus.Error;
        }
        else if (Items.Any(i => i.IsActivelyTransferring))
        {
            GroupSyncStatus = FootageSyncStatus.Uploading;
        }
        else if (TotalCount > 0 && SyncedCount == TotalCount)
        {
            GroupSyncStatus = FootageSyncStatus.SyncedBoth;
        }
        else if (Items.Any(i => i.SyncStatus == FootageSyncStatus.Paused))
        {
            GroupSyncStatus = FootageSyncStatus.Paused;
        }
        else
        {
            GroupSyncStatus = FootageSyncStatus.LocalOnly;
        }

        SyncTooltipText = (TotalCount > 0 && SyncedCount == TotalCount)
            ? (isId ? $"Semua {TotalCount} klip tersinkron di Cloud" : $"All {TotalCount} clips synced in Cloud")
            : (isId ? $"{SyncedCount} di Cloud, {TotalCount - SyncedCount} belum upload" : $"{SyncedCount} in Cloud, {TotalCount - SyncedCount} pending");

        var locations = Items
            .Select(i => i.LocationName?.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select((s, idx) => (Name: s!, Index: idx))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Min(x => x.Index))
            .Select(g => g.First().Name)
            .ToList();

        LocationSummary = locations.Count switch
        {
            0 => string.Empty,
            1 => locations[0],
            2 => $"{locations[0]}  •  {locations[1]}",
            _ => $"{locations[0]}  •  {locations[1]} (+{locations.Count - 2})"
        };
    }
}

public readonly record struct TimelineGroupSpan(
    int GroupIndex,
    DateOnly Date,
    int ItemCount,
    double TopPx,
    double HeightPx,
    double NormalizedStart,
    double NormalizedEnd)
{
    public double BottomPx => TopPx + HeightPx;
}

public readonly record struct TimelineRailMarker(
    TimelineRailMarkerKind Kind,
    string Label,
    DateOnly Date,
    int TargetGroupIndex,
    double NormalizedPosition,
    double PixelY);

public readonly record struct TimelineScrubTarget(
    int GroupIndex,
    DateOnly Date,
    double NormalizedRatio,
    double DocumentOffsetPx,
    double IntraGroupOffsetPx,
    double IntraGroupFraction);

public sealed class TimelineScrubberLayout
{
    public static TimelineScrubberLayout Empty { get; } = new();

    public IReadOnlyList<TimelineGroupSpan> GroupSpans { get; init; } = [];
    public IReadOnlyList<TimelineRailMarker> Markers { get; init; } = [];
    public double TotalExtentPx { get; init; }
    public double TrackHeightPx { get; init; }
    public int Columns { get; init; }
    public int DistinctYearCount { get; init; }
    public int DistinctMonthCount { get; init; }

    public bool HasGroups => GroupSpans.Count > 0;
}
