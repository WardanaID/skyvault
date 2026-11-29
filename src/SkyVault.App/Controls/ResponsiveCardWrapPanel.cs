using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace SkyVault.App.Controls;

/// <summary>
/// Deterministic single-pass integer-pixel multi-column card grid panel.
/// Eliminates WinUI 3 UniformGridLayout floating-point rounding LayoutCycleException during window resize/maximize.
/// </summary>
public sealed class ResponsiveCardWrapPanel : Panel
{
    public static readonly DependencyProperty MinCardWidthProperty = DependencyProperty.Register(
        nameof(MinCardWidth),
        typeof(double),
        typeof(ResponsiveCardWrapPanel),
        new PropertyMetadata(256.0, OnLayoutMetricChanged));

    public static readonly DependencyProperty CardHeightProperty = DependencyProperty.Register(
        nameof(CardHeight),
        typeof(double),
        typeof(ResponsiveCardWrapPanel),
        new PropertyMetadata(192.0, OnLayoutMetricChanged));

    public static readonly DependencyProperty ColumnSpacingProperty = DependencyProperty.Register(
        nameof(ColumnSpacing),
        typeof(double),
        typeof(ResponsiveCardWrapPanel),
        new PropertyMetadata(14.0, OnLayoutMetricChanged));

    public static readonly DependencyProperty RowSpacingProperty = DependencyProperty.Register(
        nameof(RowSpacing),
        typeof(double),
        typeof(ResponsiveCardWrapPanel),
        new PropertyMetadata(14.0, OnLayoutMetricChanged));

    public double MinCardWidth
    {
        get => (double)GetValue(MinCardWidthProperty);
        set => SetValue(MinCardWidthProperty, value);
    }

    public double CardHeight
    {
        get => (double)GetValue(CardHeightProperty);
        set => SetValue(CardHeightProperty, value);
    }

    public double ColumnSpacing
    {
        get => (double)GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    private static void OnLayoutMetricChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ResponsiveCardWrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    private (int Cols, int ItemWidth, int ItemHeight, int GapX, int GapY, int SafeContainerWidth) ComputeGridMetrics(double rawWidth)
    {
        int containerW = double.IsInfinity(rawWidth) || double.IsNaN(rawWidth) || rawWidth <= 0
            ? 1040
            : Math.Max(180, (int)Math.Floor(rawWidth));

        int minW = Math.Max(160, (int)Math.Round(MinCardWidth));
        int itemH = Math.Max(120, (int)Math.Round(CardHeight));
        int gapX = Math.Max(0, (int)Math.Round(ColumnSpacing));
        int gapY = Math.Max(0, (int)Math.Round(RowSpacing));

        int cols = Math.Max(1, (containerW + gapX) / (minW + gapX));
        int itemW = Math.Max(120, (containerW - ((cols - 1) * gapX)) / cols);

        return (cols, itemW, itemH, gapX, gapY, containerW);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Children.Count;
        var (cols, itemW, itemH, _, gapY, containerW) = ComputeGridMetrics(availableSize.Width);

        if (count == 0)
        {
            return new Size(containerW, 0);
        }

        var childMeasureSize = new Size(itemW, itemH);
        for (int i = 0; i < count; i++)
        {
            Children[i].Measure(childMeasureSize);
        }

        int rows = (count + cols - 1) / cols;
        double totalHeight = (rows * itemH) + (Math.Max(0, rows - 1) * gapY);
        return new Size(containerW, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Children.Count;
        var (cols, itemW, itemH, gapX, gapY, _) = ComputeGridMetrics(finalSize.Width);

        for (int i = 0; i < count; i++)
        {
            int row = i / cols;
            int col = i % cols;
            double x = col * (itemW + gapX);
            double y = row * (itemH + gapY);
            Children[i].Arrange(new Rect(x, y, itemW, itemH));
        }

        int rows = count == 0 ? 0 : (count + cols - 1) / cols;
        double totalHeight = count == 0 ? 0 : (rows * itemH) + (Math.Max(0, rows - 1) * gapY);
        return new Size(finalSize.Width, Math.Max(finalSize.Height, totalHeight));
    }
}
