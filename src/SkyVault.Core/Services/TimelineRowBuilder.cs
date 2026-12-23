using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Flattens grouped <see cref="DateTimelineGroup"/> collections into deterministic row-level
/// entries for O(viewport) ListView virtualization, keeping 1:1 geometric parity with
/// <see cref="TimelineScrubberCalculator"/>.
/// </summary>
public static class TimelineRowBuilder
{
    public static TimelineRowProjection Build(
        IReadOnlyList<DateTimelineGroup> groups,
        int columns,
        double cardHeight = TimelineScrubberCalculator.DefaultCardHeight)
    {
        if (groups is null || groups.Count == 0)
        {
            return TimelineRowProjection.Empty;
        }

        int safeCols = Math.Max(1, columns);
        int safeCardH = Math.Max(120, (int)Math.Round(double.IsNaN(cardHeight) || cardHeight <= 0
            ? TimelineScrubberCalculator.DefaultCardHeight
            : cardHeight));

        int estimatedRows = groups.Count;
        for (int i = 0; i < groups.Count; i++)
        {
            int c = groups[i].Items.Count;
            if (c > 0)
            {
                estimatedRows += (c + safeCols - 1) / safeCols;
            }
        }

        var rows = new List<TimelineRowEntry>(estimatedRows);
        var groupFirstRows = new int[groups.Count];
        var groupRowCounts = new int[groups.Count];

        for (int gIdx = 0; gIdx < groups.Count; gIdx++)
        {
            var group = groups[gIdx];
            int itemCount = group.Items.Count;
            int cardRowCount = itemCount <= 0 ? 0 : (itemCount + safeCols - 1) / safeCols;

            groupFirstRows[gIdx] = rows.Count;
            groupRowCounts[gIdx] = 1 + cardRowCount;

            bool headerIsLast = cardRowCount == 0;
            double headerBottomMargin = headerIsLast
                ? TimelineScrubberCalculator.GroupItemBottomMargin
                : TimelineScrubberCalculator.GroupHeaderBottomSpacing;

            rows.Add(new TimelineRowEntry
            {
                IsHeader = true,
                Group = group,
                GroupIndex = gIdx,
                RowIndexInGroup = -1,
                TotalCardRowsInGroup = cardRowCount,
                IsLastRowInGroup = headerIsLast,
                Columns = safeCols,
                CardHeight = safeCardH,
                Items = [],
                BottomMarginPx = headerBottomMargin,
                EstimatedHeightPx = TimelineScrubberCalculator.GroupHeaderHeight + headerBottomMargin
            });

            for (int r = 0; r < cardRowCount; r++)
            {
                int start = r * safeCols;
                int len = Math.Min(safeCols, itemCount - start);
                var slice = new UnifiedFootageItem[len];
                for (int k = 0; k < len; k++)
                {
                    slice[k] = group.Items[start + k];
                }

                bool isLast = r == cardRowCount - 1;
                double bottomMargin = isLast
                    ? TimelineScrubberCalculator.GroupItemBottomMargin
                    : TimelineScrubberCalculator.DefaultRowSpacing;

                rows.Add(new TimelineRowEntry
                {
                    IsHeader = false,
                    Group = group,
                    GroupIndex = gIdx,
                    RowIndexInGroup = r,
                    TotalCardRowsInGroup = cardRowCount,
                    IsLastRowInGroup = isLast,
                    Columns = safeCols,
                    CardHeight = safeCardH,
                    Items = slice,
                    BottomMarginPx = bottomMargin,
                    EstimatedHeightPx = safeCardH + bottomMargin
                });
            }
        }

        return new TimelineRowProjection
        {
            Rows = rows,
            GroupFirstRowIndices = groupFirstRows,
            GroupRowCounts = groupRowCounts,
            Columns = safeCols,
            CardHeight = safeCardH
        };
    }

    /// <summary>
    /// Maps a <see cref="TimelineScrubTarget"/> directly to the closest row index (header or exact card row)
    /// inside a large date group, enabling instant virtualized jumps even inside 500-clip days.
    /// </summary>
    public static int ResolveRowIndexForScrubTarget(TimelineRowProjection projection, TimelineScrubTarget target)
    {
        if (projection is null || !projection.HasRows)
        {
            return 0;
        }

        int groupIdx = Math.Clamp(target.GroupIndex, 0, projection.GroupFirstRowIndices.Count - 1);
        int firstRow = projection.GroupFirstRowIndices[groupIdx];
        int groupRows = projection.GroupRowCounts[groupIdx];
        if (groupRows <= 1)
        {
            return firstRow;
        }

        double headerSpan = TimelineScrubberCalculator.GroupHeaderHeight + TimelineScrubberCalculator.GroupHeaderBottomSpacing;
        if (target.IntraGroupOffsetPx <= headerSpan * 0.85)
        {
            return firstRow;
        }

        double rowPitch = Math.Max(1.0, projection.CardHeight + TimelineScrubberCalculator.DefaultRowSpacing);
        int cardRowOffset = (int)Math.Floor((target.IntraGroupOffsetPx - headerSpan) / rowPitch);
        int maxCardRowIdx = groupRows - 2; // exclude header
        int clampedCardRow = Math.Clamp(cardRowOffset, 0, Math.Max(0, maxCardRowIdx));
        return Math.Clamp(firstRow + 1 + clampedCardRow, 0, projection.Rows.Count - 1);
    }

    /// <summary>
    /// Computes the exact intra-group fraction (0..1) corresponding to a visible row and a fraction within that row.
    /// </summary>
    public static double ComputeIntraGroupFractionForRow(
        TimelineRowEntry row,
        double fractionWithinRow,
        double groupTotalHeightPx)
    {
        if (row is null || groupTotalHeightPx <= 1.0)
        {
            return 0.0;
        }

        double clampedWithin = Math.Clamp(fractionWithinRow, 0.0, 1.0);
        double headerSpan = TimelineScrubberCalculator.GroupHeaderHeight + TimelineScrubberCalculator.GroupHeaderBottomSpacing;

        double yInGroup;
        if (row.IsHeader)
        {
            yInGroup = clampedWithin * row.EstimatedHeightPx;
        }
        else
        {
            double rowPitch = row.CardHeight + TimelineScrubberCalculator.DefaultRowSpacing;
            yInGroup = headerSpan + (row.RowIndexInGroup * rowPitch) + (clampedWithin * row.EstimatedHeightPx);
        }

        return Math.Clamp(yInGroup / groupTotalHeightPx, 0.0, 1.0);
    }
}
