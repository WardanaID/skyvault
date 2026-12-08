using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class TimelineScrubberCalculatorTests
{
    [Fact]
    public void BuildLayout_EmptyInput_ReturnsEmptyLayout()
    {
        var layout = TimelineScrubberCalculator.BuildLayout([], 1040, 264, 500, "id-ID");

        Assert.False(layout.HasGroups);
        Assert.Empty(layout.GroupSpans);
        Assert.Empty(layout.Markers);

        var resolved = TimelineScrubberCalculator.ResolveAtRatio(layout, 0.5);
        Assert.Equal(0, resolved.GroupIndex);
    }

    [Fact]
    public void BuildLayout_MultiYearCatalog_GeneratesYearLabelsAndMonthDotsWithoutOverlap()
    {
        var entries = new List<(DateOnly Date, int ItemCount)>
        {
            (new DateOnly(2026, 12, 8), 18),
            (new DateOnly(2026, 10, 20), 9),
            (new DateOnly(2026, 8, 14), 12),
            (new DateOnly(2025, 11, 3), 24),
            (new DateOnly(2025, 10, 18), 15),
            (new DateOnly(2025, 6, 5), 8),
            (new DateOnly(2024, 12, 29), 10)
        };

        var layout = TimelineScrubberCalculator.BuildLayoutFromEntries(
            entries,
            containerWidth: 1100,
            minCardWidth: 264,
            trackHeightPx: 480,
            languageCode: "id-ID");

        Assert.True(layout.HasGroups);
        Assert.Equal(4, layout.Columns);
        Assert.Equal(3, layout.DistinctYearCount);
        Assert.Equal(7, layout.DistinctMonthCount);
        Assert.Equal(0.0, layout.GroupSpans[0].NormalizedStart, precision: 5);
        Assert.Equal(1.0, layout.GroupSpans[^1].NormalizedEnd, precision: 5);

        var primaryLabels = layout.Markers
            .Where(m => m.Kind == TimelineRailMarkerKind.PrimaryLabel)
            .Select(m => m.Label)
            .ToList();

        Assert.Equal(["2026", "2025", "2024"], primaryLabels);
        Assert.Contains(layout.Markers, m => m.Kind == TimelineRailMarkerKind.Dot);

        // Verify strict monotonic vertical ordering & anti-overlap spacing on rail
        for (int i = 1; i < layout.Markers.Count; i++)
        {
            double gap = layout.Markers[i].PixelY - layout.Markers[i - 1].PixelY;
            Assert.True(gap >= 10.0 - 1e-6, $"Markers {i - 1} and {i} are too close ({gap:0.##}px)");
        }
    }

    [Fact]
    public void BuildLayout_ProportionalHeights_WeightLargeGroupsAccuratelyAndRoundTripRatios()
    {
        // Group 0 has 40 clips (10 rows at 4 cols -> tall), Group 1 & 2 have 2 clips each (1 row -> short)
        var entries = new List<(DateOnly Date, int ItemCount)>
        {
            (new DateOnly(2026, 11, 15), 40),
            (new DateOnly(2026, 10, 10), 2),
            (new DateOnly(2026, 9, 5), 2)
        };

        var layout = TimelineScrubberCalculator.BuildLayoutFromEntries(
            entries,
            containerWidth: 1100,
            minCardWidth: 264,
            trackHeightPx: 400,
            languageCode: "id-ID");

        // Group 0 should occupy the majority (> 70%) of the vertical timeline span
        double group0Share = layout.GroupSpans[0].NormalizedEnd - layout.GroupSpans[0].NormalizedStart;
        Assert.True(group0Share > 0.70, $"Expected large group to occupy >70% of track, got {group0Share:P1}");

        // Resolving at 0.0 -> first group; at 0.5 -> still inside tall first group; at 1.0 -> last group
        var topTarget = TimelineScrubberCalculator.ResolveAtRatio(layout, 0.0);
        Assert.Equal(0, topTarget.GroupIndex);
        Assert.Equal(new DateOnly(2026, 11, 15), topTarget.Date);

        var midTarget = TimelineScrubberCalculator.ResolveAtRatio(layout, 0.5);
        Assert.Equal(0, midTarget.GroupIndex);
        Assert.True(midTarget.IntraGroupFraction > 0.4);

        var bottomTarget = TimelineScrubberCalculator.ResolveAtRatio(layout, 1.0);
        Assert.Equal(2, bottomTarget.GroupIndex);
        Assert.Equal(new DateOnly(2026, 9, 5), bottomTarget.Date);

        // Round-trip ratio for middle of Group 1 resolves back to Group 1
        double g1MidRatio = TimelineScrubberCalculator.ComputeNormalizedRatioForGroupOffset(layout, 1, 0.5);
        var g1Resolved = TimelineScrubberCalculator.ResolveAtRatio(layout, g1MidRatio);
        Assert.Equal(1, g1Resolved.GroupIndex);
        Assert.Equal(new DateOnly(2026, 10, 10), g1Resolved.Date);
    }

    [Fact]
    public void BuildLayout_CrowdedTrack_PrioritizesYearLabelsOverAdjacentDots()
    {
        // Group in Jan 2026 has tiny 1-row height right above Dec 2025 year boundary on a compact 180px track
        var entries = new List<(DateOnly Date, int ItemCount)>
        {
            (new DateOnly(2026, 10, 1), 36),
            (new DateOnly(2026, 1, 2), 1),
            (new DateOnly(2025, 12, 30), 28)
        };

        var layout = TimelineScrubberCalculator.BuildLayoutFromEntries(
            entries,
            containerWidth: 1100,
            minCardWidth: 264,
            trackHeightPx: 180,
            languageCode: "id-ID");

        var primaryLabels = layout.Markers
            .Where(m => m.Kind == TimelineRailMarkerKind.PrimaryLabel)
            .Select(m => m.Label)
            .ToList();

        Assert.Contains("2026", primaryLabels);
        Assert.Contains("2025", primaryLabels);
    }

    [Fact]
    public void FormatSliderBadgeText_SupportsIndonesianAndEnglishCleanMonthAbbreviations()
    {
        var octDate = new DateOnly(2025, 10, 18);

        Assert.Equal("18 Okt 2025", TimelineScrubberCalculator.FormatSliderBadgeText(octDate, "id-ID", includeDay: true));
        Assert.Equal("Okt 2025", TimelineScrubberCalculator.FormatSliderBadgeText(octDate, "id-ID", includeDay: false));

        Assert.Equal("Oct 18, 2025", TimelineScrubberCalculator.FormatSliderBadgeText(octDate, "en-US", includeDay: true));
        Assert.Equal("Oct 2025", TimelineScrubberCalculator.FormatSliderBadgeText(octDate, "en-US", includeDay: false));
    }
}
