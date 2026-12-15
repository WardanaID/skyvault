namespace SkyVault.Core.Services;

/// <summary>
/// Deterministic policy and math helpers for SkyVault's UI scaling (75%–200%, 25% steps)
/// and independent text size scaling (75%–200%, 5% steps).
/// </summary>
public static class UiScalingPolicy
{
    public const int MinUiScalePercent = 75;
    public const int MaxUiScalePercent = 200;
    public const int DefaultUiScalePercent = 100;
    public const int UiScaleStepPercent = 25;

    public const int MinTextScalePercent = 75;
    public const int MaxTextScalePercent = 200;
    public const int DefaultTextScalePercent = 100;
    public const int TextScaleStepPercent = 5;

    public const double MinScaledFontSize = 6.0;
    public const double MaxScaledFontSize = 96.0;

    public const double BaseTimelineThumbnailHeight = 136.0;
    public const double BaseTimelineFooterHeight = 56.0;

    public static readonly IReadOnlyList<int> UiScalePresets = [75, 100, 125, 150, 175, 200];

    public static int NormalizeUiScalePercent(int rawPercent)
    {
        if (rawPercent <= 0)
        {
            return DefaultUiScalePercent;
        }

        int clamped = Math.Clamp(rawPercent, MinUiScalePercent, MaxUiScalePercent);
        int offset = clamped - MinUiScalePercent;
        int snappedStep = (int)Math.Round(offset / (double)UiScaleStepPercent, MidpointRounding.AwayFromZero);
        int snapped = MinUiScalePercent + (snappedStep * UiScaleStepPercent);
        return Math.Clamp(snapped, MinUiScalePercent, MaxUiScalePercent);
    }

    public static int StepUiScale(int currentPercent, int direction)
    {
        int normalized = NormalizeUiScalePercent(currentPercent);
        if (direction == 0)
        {
            return normalized;
        }

        int delta = direction > 0 ? UiScaleStepPercent : -UiScaleStepPercent;
        return Math.Clamp(normalized + delta, MinUiScalePercent, MaxUiScalePercent);
    }

    public static bool CanDecreaseUiScale(int percent) => NormalizeUiScalePercent(percent) > MinUiScalePercent;

    public static bool CanIncreaseUiScale(int percent) => NormalizeUiScalePercent(percent) < MaxUiScalePercent;

    public static double ToUiScaleFactor(int percent) => NormalizeUiScalePercent(percent) / 100.0;

    public static int NormalizeTextScalePercent(int rawPercent)
    {
        if (rawPercent <= 0)
        {
            return DefaultTextScalePercent;
        }

        int clamped = Math.Clamp(rawPercent, MinTextScalePercent, MaxTextScalePercent);
        int offset = clamped - MinTextScalePercent;
        int snappedStep = (int)Math.Round(offset / (double)TextScaleStepPercent, MidpointRounding.AwayFromZero);
        int snapped = MinTextScalePercent + (snappedStep * TextScaleStepPercent);
        return Math.Clamp(snapped, MinTextScalePercent, MaxTextScalePercent);
    }

    public static int StepTextScale(int currentPercent, int direction)
    {
        int normalized = NormalizeTextScalePercent(currentPercent);
        if (direction == 0)
        {
            return normalized;
        }

        int delta = direction > 0 ? TextScaleStepPercent : -TextScaleStepPercent;
        return Math.Clamp(normalized + delta, MinTextScalePercent, MaxTextScalePercent);
    }

    public static bool CanDecreaseTextScale(int percent) => NormalizeTextScalePercent(percent) > MinTextScalePercent;

    public static bool CanIncreaseTextScale(int percent) => NormalizeTextScalePercent(percent) < MaxTextScalePercent;

    public static double ToTextScaleFactor(int percent) => NormalizeTextScalePercent(percent) / 100.0;

    public static double ComputeScaledFontSize(double baseFontSize, int textScalePercent)
    {
        double safeBase = double.IsNaN(baseFontSize) || double.IsInfinity(baseFontSize) || baseFontSize <= 0
            ? 14.0
            : baseFontSize;
        double factor = ToTextScaleFactor(textScalePercent);
        return Math.Clamp(Math.Round(safeBase * factor, 2), MinScaledFontSize, MaxScaledFontSize);
    }

    public static double ComputeScaledLineHeight(double baseLineHeight, int textScalePercent)
    {
        if (double.IsNaN(baseLineHeight) || double.IsInfinity(baseLineHeight) || baseLineHeight <= 0)
        {
            return 0.0;
        }

        double factor = ToTextScaleFactor(textScalePercent);
        return Math.Clamp(Math.Round(baseLineHeight * factor, 2), 8.0, 144.0);
    }

    /// <summary>
    /// Computes the logical viewport size passed to the root UI tree so that applying a
    /// ScaleTransform of <c>uiScaleFactor</c> fills the physical client area edge-to-edge without clipping or dead margins.
    /// </summary>
    public static (double LogicalWidth, double LogicalHeight) ComputeLogicalViewportSize(
        double physicalWidth,
        double physicalHeight,
        int uiScalePercent)
    {
        double scale = ToUiScaleFactor(uiScalePercent);
        double logicalW = double.IsInfinity(physicalWidth) || double.IsNaN(physicalWidth)
            ? physicalWidth
            : Math.Max(1.0, physicalWidth / scale);
        double logicalH = double.IsInfinity(physicalHeight) || double.IsNaN(physicalHeight)
            ? physicalHeight
            : Math.Max(1.0, physicalHeight / scale);
        return (logicalW, logicalH);
    }

    /// <summary>
    /// Computes the logical right padding for the custom integrated title bar so right-aligned status pills
    /// never overlap Windows native caption buttons (Minimize/Maximize/Close) at 75% UI scale and never waste space at 200%.
    /// </summary>
    public static double ComputeTitleBarRightPadding(
        double captionInsetDips,
        int uiScalePercent,
        double fallbackRightPaddingDips = 148.0)
    {
        double scale = ToUiScaleFactor(uiScalePercent);
        double physicalRightDips = captionInsetDips > 40.0
            ? captionInsetDips + 10.0
            : fallbackRightPaddingDips;
        return Math.Round(Math.Max(64.0, physicalRightDips / scale), 1);
    }

    /// <summary>
    /// Keeps timeline footage card height at the standard 192px for <= 100% text scale,
    /// and expands the metadata footer proportionally above 100% so filenames &amp; resolution badges never clip.
    /// </summary>
    public static double ComputeTimelineCardHeight(int textScalePercent)
    {
        double textFactor = ToTextScaleFactor(textScalePercent);
        if (textFactor <= 1.001)
        {
            return BaseTimelineThumbnailHeight + BaseTimelineFooterHeight; // 192.0
        }

        return BaseTimelineThumbnailHeight + Math.Round(BaseTimelineFooterHeight * textFactor);
    }
}
