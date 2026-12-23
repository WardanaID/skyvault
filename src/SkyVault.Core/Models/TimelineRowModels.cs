namespace SkyVault.Core.Models;

/// <summary>
/// Single visual row in a row-virtualized timeline ListView.
/// Either a date section header row or one horizontal row of up to <see cref="Columns"/> footage cards.
/// </summary>
public sealed class TimelineRowEntry
{
    public bool IsHeader { get; init; }
    public DateTimelineGroup Group { get; init; } = new();
    public int GroupIndex { get; init; }

    /// <summary>
    /// 0-based card row index inside <see cref="Group"/>, or -1 for header rows.
    /// </summary>
    public int RowIndexInGroup { get; init; } = -1;

    public int TotalCardRowsInGroup { get; init; }
    public bool IsLastRowInGroup { get; init; }
    public int Columns { get; init; }
    public double CardHeight { get; init; }
    public IReadOnlyList<UnifiedFootageItem> Items { get; init; } = [];

    /// <summary>
    /// Exact bottom margin for this ListView row so total visual rhythm matches
    /// <see cref="Services.TimelineScrubberCalculator"/> pixel-for-pixel.
    /// </summary>
    public double BottomMarginPx { get; init; }

    public double EstimatedHeightPx { get; init; }
}

/// <summary>
/// Flattened row projection built from grouped <see cref="DateTimelineGroup"/> data.
/// Enables O(viewport) WinUI container recycling even with 10,000+ clips in a single day.
/// </summary>
public sealed class TimelineRowProjection
{
    public static TimelineRowProjection Empty { get; } = new();

    public IReadOnlyList<TimelineRowEntry> Rows { get; init; } = [];
    public IReadOnlyList<int> GroupFirstRowIndices { get; init; } = [];
    public IReadOnlyList<int> GroupRowCounts { get; init; } = [];
    public int Columns { get; init; }
    public double CardHeight { get; init; }

    public bool HasRows => Rows.Count > 0;
}
