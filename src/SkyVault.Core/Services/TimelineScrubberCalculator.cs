using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Deterministic timeline scrubber geometry &amp; date resolution engine.
/// Mirrors <c>ResponsiveCardWrapPanel</c> integer grid metrics 1:1 so every virtualized
/// <see cref="DateTimelineGroup"/> maps to an exact proportional coordinate along the side timeline track.
/// </summary>
public static class TimelineScrubberCalculator
{
    public const double DefaultCardHeight = 192.0;
    public const double DefaultColumnSpacing = 14.0;
    public const double DefaultRowSpacing = 14.0;
    public const double GroupHeaderHeight = 32.0;
    public const double GroupHeaderBottomSpacing = 10.0;
    public const double GroupItemBottomMargin = 22.0;
    public const double ListTopPadding = 2.0;
    public const double ListBottomPadding = 14.0;

    private const double MinLabelToLabelGapPx = 26.0;
    private const double MinLabelToDotGapPx = 15.0;
    private const double MinDotToDotGapPx = 10.0;

    private static readonly string[] IdMonthsShort =
        ["Jan", "Feb", "Mar", "Apr", "Mei", "Jun", "Jul", "Agu", "Sep", "Okt", "Nov", "Des"];

    private static readonly string[] EnMonthsShort =
        ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    public static int ComputeColumnCount(double rawContainerWidth, double minCardWidth)
    {
        int containerW = double.IsInfinity(rawContainerWidth) || double.IsNaN(rawContainerWidth) || rawContainerWidth <= 0
            ? 1040
            : Math.Max(180, (int)Math.Floor(rawContainerWidth));

        int minW = Math.Max(160, (int)Math.Round(minCardWidth));
        int gapX = (int)Math.Round(DefaultColumnSpacing);
        return Math.Max(1, (containerW + gapX) / (minW + gapX));
    }

    public static double ComputeGroupHeight(int itemCount, int columns, double cardHeight = DefaultCardHeight)
    {
        int safeCols = Math.Max(1, columns);
        int itemH = Math.Max(120, (int)Math.Round(double.IsNaN(cardHeight) || cardHeight <= 0 ? DefaultCardHeight : cardHeight));
        int gapY = (int)Math.Round(DefaultRowSpacing);

        int rows = itemCount <= 0 ? 0 : (itemCount + safeCols - 1) / safeCols;
        double cardsHeight = rows == 0 ? 0.0 : (rows * itemH) + (Math.Max(0, rows - 1) * gapY);
        return GroupHeaderHeight + GroupHeaderBottomSpacing + cardsHeight + GroupItemBottomMargin;
    }

    public static TimelineScrubberLayout BuildLayout(
        IReadOnlyList<DateTimelineGroup> groups,
        double containerWidth,
        double minCardWidth,
        double trackHeightPx,
        string languageCode = "id-ID",
        double cardHeight = DefaultCardHeight)
    {
        if (groups is null || groups.Count == 0)
        {
            return TimelineScrubberLayout.Empty;
        }

        var entries = new (DateOnly Date, int ItemCount)[groups.Count];
        for (int i = 0; i < groups.Count; i++)
        {
            entries[i] = (groups[i].Date, groups[i].Items.Count);
        }

        return BuildLayoutFromEntries(entries, containerWidth, minCardWidth, trackHeightPx, languageCode, cardHeight);
    }

    public static TimelineScrubberLayout BuildLayoutFromEntries(
        IReadOnlyList<(DateOnly Date, int ItemCount)> groups,
        double containerWidth,
        double minCardWidth,
        double trackHeightPx,
        string languageCode = "id-ID",
        double cardHeight = DefaultCardHeight)
    {
        if (groups is null || groups.Count == 0)
        {
            return TimelineScrubberLayout.Empty;
        }

        int cols = ComputeColumnCount(containerWidth, minCardWidth);
        double usableTrackH = double.IsNaN(trackHeightPx) || double.IsInfinity(trackHeightPx) || trackHeightPx <= 0
            ? 420.0
            : Math.Max(48.0, trackHeightPx);

        var rawSpans = new (DateOnly Date, int Count, double TopPx, double HeightPx)[groups.Count];
        var distinctYears = new HashSet<int>();
        var distinctMonths = new HashSet<int>();

        double cursorY = ListTopPadding;
        for (int i = 0; i < groups.Count; i++)
        {
            var (date, count) = groups[i];
            double h = ComputeGroupHeight(count, cols, cardHeight);
            rawSpans[i] = (date, count, cursorY, h);
            cursorY += h;

            distinctYears.Add(date.Year);
            distinctMonths.Add((date.Year * 12) + date.Month);
        }

        double totalExtent = Math.Max(1.0, cursorY + ListBottomPadding);

        var spans = new List<TimelineGroupSpan>(groups.Count);
        for (int i = 0; i < rawSpans.Length; i++)
        {
            var raw = rawSpans[i];
            double normStart = i == 0 ? 0.0 : Math.Clamp(raw.TopPx / totalExtent, 0.0, 1.0);
            double normEnd = i == rawSpans.Length - 1 ? 1.0 : Math.Clamp((raw.TopPx + raw.HeightPx) / totalExtent, normStart, 1.0);
            spans.Add(new TimelineGroupSpan(
                GroupIndex: i,
                Date: raw.Date,
                ItemCount: raw.Count,
                TopPx: raw.TopPx,
                HeightPx: raw.HeightPx,
                NormalizedStart: normStart,
                NormalizedEnd: normEnd));
        }

        var markers = BuildAdaptiveMarkers(
            spans,
            distinctYears.Count,
            distinctMonths.Count,
            usableTrackH,
            languageCode);

        return new TimelineScrubberLayout
        {
            GroupSpans = spans,
            Markers = markers,
            TotalExtentPx = totalExtent,
            TrackHeightPx = usableTrackH,
            Columns = cols,
            DistinctYearCount = distinctYears.Count,
            DistinctMonthCount = distinctMonths.Count
        };
    }

    public static TimelineScrubTarget ResolveAtRatio(TimelineScrubberLayout layout, double normalizedRatio)
    {
        if (layout is null || !layout.HasGroups)
        {
            return new TimelineScrubTarget(0, DateOnly.FromDateTime(DateTime.Today), 0.0, 0.0, 0.0, 0.0);
        }

        double clampedRatio = double.IsNaN(normalizedRatio)
            ? 0.0
            : Math.Clamp(normalizedRatio, 0.0, 1.0);

        var spans = layout.GroupSpans;
        if (spans.Count == 1)
        {
            var only = spans[0];
            double docOffset = clampedRatio * layout.TotalExtentPx;
            double intraPx = Math.Clamp(docOffset - only.TopPx, 0.0, Math.Max(0.0, only.HeightPx));
            double intraFrac = only.HeightPx > 0.1 ? Math.Clamp(intraPx / only.HeightPx, 0.0, 1.0) : 0.0;
            return new TimelineScrubTarget(0, only.Date, clampedRatio, docOffset, intraPx, intraFrac);
        }

        // Binary search by NormalizedEnd so every group's proportional span is reachable
        int lo = 0;
        int hi = spans.Count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (clampedRatio <= spans[mid].NormalizedEnd)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        var matched = spans[lo];
        double targetDocY = clampedRatio * layout.TotalExtentPx;
        double intraOffsetPx = Math.Clamp(targetDocY - matched.TopPx, 0.0, Math.Max(0.0, matched.HeightPx));
        double intraFraction = matched.HeightPx > 0.1
            ? Math.Clamp(intraOffsetPx / matched.HeightPx, 0.0, 1.0)
            : 0.0;

        return new TimelineScrubTarget(
            GroupIndex: matched.GroupIndex,
            Date: matched.Date,
            NormalizedRatio: clampedRatio,
            DocumentOffsetPx: targetDocY,
            IntraGroupOffsetPx: intraOffsetPx,
            IntraGroupFraction: intraFraction);
    }

    public static double ComputeNormalizedRatioForGroupOffset(
        TimelineScrubberLayout layout,
        int groupIndex,
        double intraGroupFraction = 0.0)
    {
        if (layout is null || !layout.HasGroups || layout.TotalExtentPx <= 0.1)
        {
            return 0.0;
        }

        int idx = Math.Clamp(groupIndex, 0, layout.GroupSpans.Count - 1);
        var span = layout.GroupSpans[idx];
        double frac = double.IsNaN(intraGroupFraction) ? 0.0 : Math.Clamp(intraGroupFraction, 0.0, 1.0);
        double docY = span.TopPx + (span.HeightPx * frac);
        return Math.Clamp(docY / layout.TotalExtentPx, 0.0, 1.0);
    }

    public static string GetShortMonthName(int month, string languageCode = "id-ID")
    {
        int idx = Math.Clamp(month - 1, 0, 11);
        bool isId = string.IsNullOrWhiteSpace(languageCode) ||
                    languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);
        return isId ? IdMonthsShort[idx] : EnMonthsShort[idx];
    }

    /// <summary>
    /// Formats the compact badge shown directly at the side slider thumb position (e.g. "12 Okt 2025" or "Okt 2025").
    /// </summary>
    public static string FormatSliderBadgeText(
        DateOnly date,
        string languageCode = "id-ID",
        bool includeDay = true)
    {
        string month = GetShortMonthName(date.Month, languageCode);
        if (!includeDay)
        {
            return $"{month} {date.Year:0000}";
        }

        bool isId = string.IsNullOrWhiteSpace(languageCode) ||
                    languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);
        return isId
            ? $"{date.Day:00} {month} {date.Year:0000}"
            : $"{month} {date.Day}, {date.Year:0000}";
    }

    private static List<TimelineRailMarker> BuildAdaptiveMarkers(
        IReadOnlyList<TimelineGroupSpan> spans,
        int distinctYearCount,
        int distinctMonthCount,
        double usableTrackH,
        string languageCode)
    {
        var candidates = new List<(TimelineRailMarkerKind Kind, string Label, DateOnly Date, int GroupIndex, double NormPos)>(spans.Count + 4);

        if (spans.Count == 1)
        {
            var only = spans[0];
            string topLabel = $"{only.Date.Day:00} {GetShortMonthName(only.Date.Month, languageCode)}";
            candidates.Add((TimelineRailMarkerKind.PrimaryLabel, topLabel, only.Date, 0, 0.0));

            int dotSteps = usableTrackH >= 240 ? 4 : 2;
            for (int step = 1; step <= dotSteps; step++)
            {
                double norm = step / (double)dotSteps;
                candidates.Add((TimelineRailMarkerKind.Dot, string.Empty, only.Date, 0, norm));
            }
        }
        else if (distinctYearCount >= 2)
        {
            // Google Photos multi-year scale: Year labels ("2026", "2025", ...) + subtle month/date checkpoint dots
            int lastYear = int.MinValue;
            int lastYearMonth = int.MinValue;
            bool includeIntraMonthDots = distinctMonthCount <= 6;

            for (int i = 0; i < spans.Count; i++)
            {
                var s = spans[i];
                int ym = (s.Date.Year * 12) + s.Date.Month;

                if (s.Date.Year != lastYear)
                {
                    lastYear = s.Date.Year;
                    lastYearMonth = ym;
                    candidates.Add((
                        TimelineRailMarkerKind.PrimaryLabel,
                        s.Date.Year.ToString("0000"),
                        s.Date,
                        s.GroupIndex,
                        s.NormalizedStart));
                }
                else if (ym != lastYearMonth)
                {
                    lastYearMonth = ym;
                    candidates.Add((
                        TimelineRailMarkerKind.Dot,
                        string.Empty,
                        s.Date,
                        s.GroupIndex,
                        s.NormalizedStart));
                }
                else if (includeIntraMonthDots)
                {
                    candidates.Add((
                        TimelineRailMarkerKind.Dot,
                        string.Empty,
                        s.Date,
                        s.GroupIndex,
                        s.NormalizedStart));
                }
            }
        }
        else if (distinctMonthCount >= 2)
        {
            // Single year across multiple months: Year label at top ("2026"), short month labels ("Nov", "Okt", ...) + date dots
            int lastMonth = int.MinValue;
            for (int i = 0; i < spans.Count; i++)
            {
                var s = spans[i];
                if (i == 0)
                {
                    lastMonth = s.Date.Month;
                    candidates.Add((
                        TimelineRailMarkerKind.PrimaryLabel,
                        s.Date.Year.ToString("0000"),
                        s.Date,
                        s.GroupIndex,
                        s.NormalizedStart));
                }
                else if (s.Date.Month != lastMonth)
                {
                    lastMonth = s.Date.Month;
                    candidates.Add((
                        TimelineRailMarkerKind.PrimaryLabel,
                        GetShortMonthName(s.Date.Month, languageCode),
                        s.Date,
                        s.GroupIndex,
                        s.NormalizedStart));
                }
                else
                {
                    candidates.Add((
                        TimelineRailMarkerKind.Dot,
                        string.Empty,
                        s.Date,
                        s.GroupIndex,
                        s.NormalizedStart));
                }
            }
        }
        else
        {
            // Single month across multiple days: Short day+month labels ("28 Des", "15 Des", ...) + dots
            for (int i = 0; i < spans.Count; i++)
            {
                var s = spans[i];
                string dayMonth = $"{s.Date.Day:00} {GetShortMonthName(s.Date.Month, languageCode)}";
                candidates.Add((
                    TimelineRailMarkerKind.PrimaryLabel,
                    dayMonth,
                    s.Date,
                    s.GroupIndex,
                    s.NormalizedStart));
            }
        }

        // Anti-overlap layout pass: PrimaryLabels take visual priority over adjacent Dots
        var accepted = new List<TimelineRailMarker>(candidates.Count);
        double lastPrimaryY = double.NegativeInfinity;

        foreach (var cand in candidates)
        {
            double y = Math.Clamp(cand.NormPos * usableTrackH, 0.0, usableTrackH);

            if (cand.Kind == TimelineRailMarkerKind.PrimaryLabel)
            {
                if (y - lastPrimaryY >= MinLabelToLabelGapPx)
                {
                    // Remove any trailing Dot(s) that would crowd this PrimaryLabel
                    while (accepted.Count > 0 &&
                           accepted[^1].Kind == TimelineRailMarkerKind.Dot &&
                           (y - accepted[^1].PixelY) < MinLabelToDotGapPx)
                    {
                        accepted.RemoveAt(accepted.Count - 1);
                    }

                    accepted.Add(new TimelineRailMarker(
                        TimelineRailMarkerKind.PrimaryLabel,
                        cand.Label,
                        cand.Date,
                        cand.GroupIndex,
                        cand.NormPos,
                        y));
                    lastPrimaryY = y;
                }
                else
                {
                    // Demote crowded label to a Dot if there is enough room for a dot
                    if (CanPlaceDot(accepted, y))
                    {
                        accepted.Add(new TimelineRailMarker(
                            TimelineRailMarkerKind.Dot,
                            string.Empty,
                            cand.Date,
                            cand.GroupIndex,
                            cand.NormPos,
                            y));
                    }
                }
            }
            else
            {
                if (CanPlaceDot(accepted, y))
                {
                    accepted.Add(new TimelineRailMarker(
                        TimelineRailMarkerKind.Dot,
                        string.Empty,
                        cand.Date,
                        cand.GroupIndex,
                        cand.NormPos,
                        y));
                }
            }
        }

        return accepted;
    }

    private static bool CanPlaceDot(List<TimelineRailMarker> accepted, double candidateY)
    {
        if (accepted.Count == 0)
        {
            return true;
        }

        var prev = accepted[^1];
        double minGap = prev.Kind == TimelineRailMarkerKind.PrimaryLabel
            ? MinLabelToDotGapPx
            : MinDotToDotGapPx;
        return (candidateY - prev.PixelY) >= minGap;
    }
}
