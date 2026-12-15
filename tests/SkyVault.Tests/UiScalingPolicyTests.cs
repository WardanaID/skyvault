using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class UiScalingPolicyTests
{
    [Fact]
    public void UiScalePresets_Cover75To200In25PercentStepsWith100Default()
    {
        Assert.Equal(75, UiScalingPolicy.MinUiScalePercent);
        Assert.Equal(200, UiScalingPolicy.MaxUiScalePercent);
        Assert.Equal(100, UiScalingPolicy.DefaultUiScalePercent);
        Assert.Equal(25, UiScalingPolicy.UiScaleStepPercent);
        Assert.Equal(new[] { 75, 100, 125, 150, 175, 200 }, UiScalingPolicy.UiScalePresets);
    }

    [Theory]
    [InlineData(-50, 100)]
    [InlineData(0, 100)]
    [InlineData(10, 75)]
    [InlineData(75, 75)]
    [InlineData(87, 75)]
    [InlineData(88, 100)]
    [InlineData(100, 100)]
    [InlineData(112, 100)]
    [InlineData(113, 125)]
    [InlineData(125, 125)]
    [InlineData(150, 150)]
    [InlineData(175, 175)]
    [InlineData(200, 200)]
    [InlineData(350, 200)]
    public void NormalizeUiScalePercent_ClampsAndSnapsTo25PercentSteps(int input, int expected)
    {
        Assert.Equal(expected, UiScalingPolicy.NormalizeUiScalePercent(input));
    }

    [Fact]
    public void StepUiScale_IncrementsAndDecrementsBy25WithinBounds()
    {
        Assert.Equal(75, UiScalingPolicy.StepUiScale(100, -1));
        Assert.Equal(75, UiScalingPolicy.StepUiScale(75, -1));
        Assert.False(UiScalingPolicy.CanDecreaseUiScale(75));
        Assert.True(UiScalingPolicy.CanIncreaseUiScale(75));

        int current = 75;
        int[] expectedAscending = [100, 125, 150, 175, 200, 200];
        foreach (int expected in expectedAscending)
        {
            current = UiScalingPolicy.StepUiScale(current, +1);
            Assert.Equal(expected, current);
        }

        Assert.False(UiScalingPolicy.CanIncreaseUiScale(200));
        Assert.True(UiScalingPolicy.CanDecreaseUiScale(200));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(50, 75)]
    [InlineData(75, 75)]
    [InlineData(82, 80)]
    [InlineData(83, 85)]
    [InlineData(100, 100)]
    [InlineData(125, 125)]
    [InlineData(148, 150)]
    [InlineData(200, 200)]
    [InlineData(260, 200)]
    public void NormalizeTextScalePercent_ClampsAndSnapsTo5PercentSteps(int input, int expected)
    {
        Assert.Equal(expected, UiScalingPolicy.NormalizeTextScalePercent(input));
    }

    [Fact]
    public void StepTextScale_IncrementsAndDecrementsBy5WithinBounds()
    {
        Assert.Equal(95, UiScalingPolicy.StepTextScale(100, -1));
        Assert.Equal(105, UiScalingPolicy.StepTextScale(100, +1));
        Assert.Equal(75, UiScalingPolicy.StepTextScale(75, -1));
        Assert.Equal(200, UiScalingPolicy.StepTextScale(200, +1));
        Assert.False(UiScalingPolicy.CanDecreaseTextScale(75));
        Assert.False(UiScalingPolicy.CanIncreaseTextScale(200));
    }

    [Fact]
    public void ComputeScaledFontSizeAndLineHeight_AreIdempotentAndClamped()
    {
        Assert.Equal(14.0, UiScalingPolicy.ComputeScaledFontSize(14.0, 100));
        Assert.Equal(10.5, UiScalingPolicy.ComputeScaledFontSize(14.0, 75));
        Assert.Equal(17.5, UiScalingPolicy.ComputeScaledFontSize(14.0, 125));
        Assert.Equal(28.0, UiScalingPolicy.ComputeScaledFontSize(14.0, 200));
        Assert.Equal(6.0, UiScalingPolicy.ComputeScaledFontSize(4.0, 75));
        Assert.Equal(96.0, UiScalingPolicy.ComputeScaledFontSize(80.0, 200));

        Assert.Equal(0.0, UiScalingPolicy.ComputeScaledLineHeight(0.0, 150));
        Assert.Equal(30.0, UiScalingPolicy.ComputeScaledLineHeight(20.0, 150));
    }

    [Fact]
    public void ComputeLogicalViewportSize_PreservesFullWindowCoverageAcrossScales()
    {
        var (w75, h75) = UiScalingPolicy.ComputeLogicalViewportSize(1420, 880, 75);
        Assert.Equal(1420.0, w75 * 0.75, precision: 6);
        Assert.Equal(880.0, h75 * 0.75, precision: 6);

        var (w100, h100) = UiScalingPolicy.ComputeLogicalViewportSize(1420, 880, 100);
        Assert.Equal(1420.0, w100, precision: 6);
        Assert.Equal(880.0, h100, precision: 6);

        var (w200, h200) = UiScalingPolicy.ComputeLogicalViewportSize(1420, 880, 200);
        Assert.Equal(710.0, w200, precision: 6);
        Assert.Equal(440.0, h200, precision: 6);
    }

    [Fact]
    public void ComputeTitleBarRightPadding_ClearsNativeCaptionButtonsAtAllScales()
    {
        double pad75 = UiScalingPolicy.ComputeTitleBarRightPadding(138.0, 75);
        double pad100 = UiScalingPolicy.ComputeTitleBarRightPadding(138.0, 100);
        double pad200 = UiScalingPolicy.ComputeTitleBarRightPadding(138.0, 200);

        Assert.Equal(148.0, pad100, precision: 1);
        Assert.True(pad75 * 0.75 >= 147.5, "At 75% UI scale, physical clearance must still protect native caption buttons.");
        Assert.True(pad200 * 2.0 >= 147.5, "At 200% UI scale, physical clearance must still protect native caption buttons.");
        Assert.True(pad200 < pad100 && pad100 < pad75);
    }

    [Fact]
    public void ComputeTimelineCardHeight_ExpandsFooterAbove100PercentTextScaleAndSyncsScrubber()
    {
        Assert.Equal(192.0, UiScalingPolicy.ComputeTimelineCardHeight(75));
        Assert.Equal(192.0, UiScalingPolicy.ComputeTimelineCardHeight(100));
        double h150 = UiScalingPolicy.ComputeTimelineCardHeight(150);
        double h200 = UiScalingPolicy.ComputeTimelineCardHeight(200);
        Assert.Equal(220.0, h150);
        Assert.Equal(248.0, h200);

        double baseGroupH = TimelineScrubberCalculator.ComputeGroupHeight(4, columns: 2, cardHeight: 192.0);
        double enlargedGroupH = TimelineScrubberCalculator.ComputeGroupHeight(4, columns: 2, cardHeight: h200);
        Assert.True(enlargedGroupH > baseGroupH);
    }

    [Fact]
    public async Task SkyVaultDatabase_PersistsAndNormalizesUiAndTextScaleSettings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SkyVaultScaleTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "skyvault_test.db");

        try
        {
            var db = new SkyVaultDatabase(dbPath);
            await db.InitializeAsync();

            var defaults = await db.LoadSettingsAsync();
            Assert.Equal(100, defaults.UiScalePercent);
            Assert.Equal(100, defaults.TextScalePercent);

            defaults.UiScalePercent = 150;
            defaults.TextScalePercent = 135;
            await db.SaveSettingsAsync(defaults);

            var reloaded = await db.LoadSettingsAsync();
            Assert.Equal(150, reloaded.UiScalePercent);
            Assert.Equal(135, reloaded.TextScalePercent);

            // Verify out-of-range values self-heal cleanly on save/load
            reloaded.UiScalePercent = 999;
            reloaded.TextScalePercent = 20;
            await db.SaveSettingsAsync(reloaded);

            var clamped = await db.LoadSettingsAsync();
            Assert.Equal(200, clamped.UiScalePercent);
            Assert.Equal(75, clamped.TextScalePercent);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
